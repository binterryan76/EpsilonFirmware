using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.QueueableCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Communication;
using EpsilonCore.Display;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Faults;
using EpsilonCore.Motion;
using EpsilonCore.Planning;
using EpsilonCore.Thermal;
using EpsilonMotion;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using UnitsNet;

namespace EpsilonCore.Engine;

/// <summary>
/// Talks to every machine's boards on one dedicated thread: sends planned commands as buffer space allows, processes
/// received messages, resolves completed commands, keeps board clocks synchronized, runs the watchdogs and applies
/// immediate commands, pauses and faults. It owns every <see cref="MachineIo"/>, so nothing it does needs a lock.
/// Other threads talk to it only through its inbox (<see cref="Post"/>). It never polls: it waits for a message or for
/// its next deadline (watchdog, pause confirmation timeout, link resend or ack, or clock sync request). Each board's
/// <see cref="BoardIo"/> holds its link and does the sending and receiving stages; this class calls them in order.
/// </summary>
/// <param name="engineLogger">Logger for errors not related to a specific machine.</param>
internal class IoManager(IResultMessageLogger engineLogger)
{
    /// <summary>
    /// The earliest a scheduled command is set to start, measured from when it is sent. Leaves time for its frames to
    /// reach the board, and for a few resends, before <see cref="Constants.RECOVERY_DEADLINE_SECONDS"/>.
    /// </summary>
    private const double SCHEDULE_LEAD_SECONDS = 0.25;

    /// <summary>
    /// How often each board's clock is sampled once it is synchronized.
    /// </summary>
    private const double CLOCK_SYNC_INTERVAL_SECONDS = 1.0;

    /// <summary>
    /// How often each board's clock is sampled until it has <see cref="CLOCK_SYNC_FAST_SAMPLE_COUNT"/> samples.
    /// </summary>
    private const double CLOCK_SYNC_FAST_INTERVAL_SECONDS = 0.2;

    /// <summary>
    /// Number of clock samples taken at <see cref="CLOCK_SYNC_FAST_INTERVAL_SECONDS"/> before slowing down.
    /// </summary>
    private const int CLOCK_SYNC_FAST_SAMPLE_COUNT = 4;

    /// <summary>
    /// A clock sync request without a response after this long is abandoned.
    /// </summary>
    private const double CLOCK_SYNC_RESPONSE_TIMEOUT_SECONDS = 2.0;

    /// <summary>
    /// Checks at startup that clock sync, which is the heartbeat, runs well within the time it takes to declare a board
    /// lost and far below the boards' <see cref="Constants.COMMUNICATION_HOLD_SECONDS"/>.
    /// </summary>
    static IoManager()
    {
        Debug.Assert(CLOCK_SYNC_INTERVAL_SECONDS + CLOCK_SYNC_RESPONSE_TIMEOUT_SECONDS < Constants.BOARD_LOST_AFTER_SECONDS,
            "A board must get a clock sync request and time to answer before it is declared lost.");
        Debug.Assert(CLOCK_SYNC_INTERVAL_SECONDS * 30 <= Constants.COMMUNICATION_HOLD_SECONDS,
            "The clock sync interval must stay well below the boards' communication hold.");
    }

    /// <summary>
    /// Extra time allowed after a conditional command's timeout before the host gives up on it.
    /// </summary>
    private const double CONDITIONAL_TIMEOUT_GRACE_SECONDS = 2.0;

    /// <summary>
    /// Extra time allowed after a scheduled command's expected duration before the host gives up on it.
    /// </summary>
    private const double SCHEDULED_COMPLETION_GRACE_SECONDS = 10.0;

    /// <summary>
    /// How long the host waits for every board to confirm a pause.
    /// </summary>
    private const double PAUSE_CONFIRMATION_TIMEOUT_SECONDS = 2.0;

    /// <summary>
    /// The longest the I/O thread waits without a message or a deadline.
    /// </summary>
    private const int MAX_WAIT_MILLISECONDS = 1000;

    /// <summary>
    /// How long to wait between attempts to find a board being reattached.
    /// </summary>
    private const double REATTACH_RETRY_SECONDS = 0.25;

    [ThreadStatic]
    private static bool isIoThread;

    private readonly BlockingCollection<IoMessage> inbox = [];
    private readonly Dictionary<uint, MachineIo> machines = [];
    private Planner? planner;
    private Thread? thread;
    private bool stopping;
    private bool pinThread;

    /// <summary>
    /// True on the I/O thread. Code running there must never wait for the I/O thread, which would deadlock.
    /// </summary>
    public static bool IsIoThread => isIoThread;

    /// <summary>
    /// Starts the I/O thread at <see cref="ThreadPriority.Highest"/>, so planning never delays talking to the boards.
    /// </summary>
    /// <param name="plannerToNotify">Receives resets, barrier results and resume messages.</param>
    /// <param name="pin">Whether to pin the thread to the last logical processor.</param>
    public void Start(Planner plannerToNotify, bool pin)
    {
        planner = plannerToNotify;
        pinThread = pin;
        thread = new Thread(Run)
        {
            // Don't keep the process alive when the application closes.
            IsBackground = true,
            Name = $"{nameof(EpsilonEngine)} I/O",
            Priority = ThreadPriority.Highest,
        };
        thread.Start();
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMilliseconds"/> for the I/O thread to finish after a <see cref="ShutdownMessage"/>.
    /// </summary>
    /// <param name="timeoutMilliseconds">How long to wait.</param>
    public void Join(int timeoutMilliseconds)
    {
        thread?.Join(timeoutMilliseconds);
        inbox.CompleteAdding();
    }

    /// <summary>
    /// Adds a message to the I/O thread's inbox. Safe to call from any thread. Ignored once the I/O thread has stopped.
    /// </summary>
    /// <param name="message">The message.</param>
    public void Post(IoMessage message)
    {
        try
        {
            inbox.Add(message);
        }
        catch (InvalidOperationException)
        {
            // The I/O thread has stopped.
        }
    }

    /// <summary>
    /// Sends immediate messages outside the link (<see cref="LinkFlags.Unsequenced"/> frames), straight from the
    /// caller's thread, and returns the names of the communicators they couldn't be sent with. Only for the emergency
    /// stop, which the I/O thread then sends again through each board's link so it is sure to arrive. Safe to call from
    /// any thread because it touches no link state and <see cref="ICommunicator.Send"/> is thread-safe.
    /// </summary>
    /// <param name="machineIo">The machine whose communicators send the messages.</param>
    /// <param name="messages">Immediate messages to send.</param>
    /// <returns>Names of the communicators the messages couldn't be sent with. Empty if every message was sent.</returns>
    public static List<string> SendUnsequenced(MachineIo machineIo, IEnumerable<BoardMessage> messages)
    {
        List<string> failures = [];
        foreach (BoardMessage message in messages)
        {
            if (!machineIo.Communicators.TryGetValue(message.CommunicatorId, out ICommunicator? communicator))
            {
                failures.Add($"communicator {message.CommunicatorId} (doesn't exist)");
                continue;
            }

            Result<byte[]> frame = Framing.Encode(LinkWindow.UnsequencedFrame(Packing.PackMessage(message.Bytes.AsSpan())));
            if (frame.IsError || !communicator.Send(frame.Value))
                failures.Add($"'{communicator.Name}'");
        }
        return failures;
    }

    /// <summary>
    /// The I/O thread: waits for a message or the next deadline, handles every waiting message, then sends, checks the
    /// watchdogs and keeps the clocks synchronized for every machine.
    /// An exception while handling a machine faults only that machine.
    /// </summary>
    private void Run()
    {
        isIoThread = true;

        if (pinThread)
        {
            Result pinned = ThreadAffinity.TryPinCurrentThread(Environment.ProcessorCount - 1);
            if (pinned.IsError)
                engineLogger.Log($"Warning: the engine's I/O thread wasn't pinned to a processor: {pinned.Exception!.Message}");
        }
        while (!stopping)
        {
            if (inbox.TryTake(out IoMessage? message, GetWaitMilliseconds()))
            {
                HandleMessageSafely(message);
                while (!stopping && inbox.TryTake(out message))
                    HandleMessageSafely(message);
            }

            if (stopping)
                break;

            foreach (MachineIo machineIo in machines.Values)
                RunMachineSafely(machineIo, () => ServiceMachine(machineIo));
        }
    }

    /// <summary>
    /// Returns how long the I/O thread can wait before a deadline is due: the earliest watchdog expiry, pause
    /// confirmation timeout, link resend, ack or poll, or clock sync request across every machine, capped at
    /// <see cref="MAX_WAIT_MILLISECONDS"/>. Everything else (frames, new commands) arrives as a message.
    /// </summary>
    /// <returns>Milliseconds to wait, at least zero.</returns>
    private int GetWaitMilliseconds()
    {
        double now = HostClock.NowSeconds;
        double deadline = now + (MAX_WAIT_MILLISECONDS / 1000.0);

        foreach (MachineIo machineIo in machines.Values)
        {
            if (machineIo.SendStatus == MachineQueueStatus.Pausing)
                deadline = Math.Min(deadline, machineIo.PauseRequestedAt + PAUSE_CONFIRMATION_TIMEOUT_SECONDS);
            if (machineIo.Reattaching is Reattachment reattaching)
                deadline = Math.Min(deadline, reattaching.Attempting || reattaching.Attached
                    ? reattaching.Deadline
                    : Math.Min(reattaching.Deadline, reattaching.NextAttemptAt));

            foreach (BoardIo boardIo in machineIo.Boards.Values)
                if (FirstCommandNotHeld(machineIo, boardIo) is { StartsAt: double startsAt } && !double.IsNaN(startsAt))
                    deadline = Math.Min(deadline, startsAt - Constants.RECOVERY_DEADLINE_SECONDS);

            if (machineIo.SendStatus == MachineQueueStatus.Running && machineIo.InFlight.Count > 0)
            {
                InFlightCommand front = machineIo.InFlight[0];
                if (ReferenceEquals(machineIo.WatchdogFront.Command, front) && front.AllMessagesSent)
                    deadline = Math.Min(deadline, machineIo.WatchdogFront.Since + GetAllowedSeconds(front));
            }

            foreach (BoardIo boardIo in machineIo.Boards.Values)
            {
                if (boardIo.IsLost)
                {
                    deadline = Math.Min(deadline, boardIo.LastPolledAt + Constants.LOST_BOARD_POLL_SECONDS);
                    continue;
                }

                deadline = Math.Min(deadline, boardIo.NextTransmitDeadline(now));
                if (boardIo.Identity is null)
                    continue;

                ClockSync clockSync = boardIo.ClockSync;
                double due = clockSync.RequestSentAt is double sentAt
                    ? sentAt + CLOCK_SYNC_RESPONSE_TIMEOUT_SECONDS
                    : clockSync.LastRequestAt + GetClockSyncInterval(clockSync);
                deadline = Math.Min(deadline, due);
            }
        }

        return (int)Math.Clamp(Math.Ceiling((deadline - now) * 1000.0), 0, MAX_WAIT_MILLISECONDS);
    }

    /// <summary>
    /// How often a board's clock is sampled.
    /// </summary>
    /// <param name="clockSync">The board's clock sync.</param>
    /// <returns>The interval in seconds.</returns>
    private static double GetClockSyncInterval(ClockSync clockSync) =>
        clockSync.SampleCount < CLOCK_SYNC_FAST_SAMPLE_COUNT ? CLOCK_SYNC_FAST_INTERVAL_SECONDS : CLOCK_SYNC_INTERVAL_SECONDS;

    /// <summary>
    /// How long a command at the front of <see cref="MachineIo.InFlight"/> may take before the watchdog faults the machine.
    /// </summary>
    /// <param name="front">The front in-flight command.</param>
    /// <returns>The allowed time in seconds.</returns>
    private static double GetAllowedSeconds(InFlightCommand front) =>
        front.QueuedCommand.Command is IConditionalCommand conditionalCommand
            ? conditionalCommand.Timeout.Seconds + CONDITIONAL_TIMEOUT_GRACE_SECONDS
            : front.QueuedCommand.ExpectedDuration.Seconds + SCHEDULED_COMPLETION_GRACE_SECONDS;

    /// <summary>
    /// Handles a message, faulting its machine if handling it throws.
    /// </summary>
    /// <param name="message">The message.</param>
    private void HandleMessageSafely(IoMessage message)
    {
        uint? machineId = message switch
        {
            AddBoardMessage m => m.MachineId,
            IdentifyBoardMessage m => m.MachineId,
            FrameReceivedMessage m => m.Communicator.MachineId,
            PlannedCommandsMessage m => m.MachineId,
            PlanFailedMessage m => m.MachineId,
            PlannerIdleMessage m => m.MachineId,
            SendImmediateMessage m => m.MachineId,
            EmergencyStopSentMessage m => m.MachineId,
            ReinitializeMessage m => m.MachineId,
            InitializationFinishedMessage m => m.MachineId,
            ReattachAttemptedMessage m => m.MachineId,
            _ => null,
        };

        if (machineId is null)
        {
            HandleEngineMessage(message);
            return;
        }

        if (!machines.TryGetValue(machineId.Value, out MachineIo? machineIo))
        {
            string error = $"{message.GetType().Name} received for machine {machineId} but that machine doesn't exist.";
            engineLogger.Log(error);
            CompleteWithError(message, error);
            return;
        }

        RunMachineSafely(machineIo, () => HandleMachineMessage(machineIo, message));
    }

    /// <summary>
    /// Completes the task carried by a message with an error, if it carries one.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="error">The error.</param>
    private static void CompleteWithError(IoMessage message, string error)
    {
        TaskCompletionSource<Result>? completion = message switch
        {
            PlannerIdleMessage m => m.Completion,
            SendImmediateMessage m => m.Completion,
            EmergencyStopSentMessage m => m.Completion,
            ReinitializeMessage m => m.Completion,
            _ => null,
        };
        completion?.TrySetResult(new InvalidOperationException(error));
        if (message is IdentifyBoardMessage identify)
            identify.Completion.TrySetResult(new InvalidOperationException(error));
    }

    /// <summary>
    /// Runs work for one machine. If it throws, the machine is faulted with <see cref="FaultType.InternalError"/> and
    /// the I/O thread keeps serving the other machines.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="work">The work.</param>
    private void RunMachineSafely(MachineIo machineIo, Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            try
            {
                Fault(machineIo, null, FaultType.InternalError, $"internal error: {ex.Message}");
            }
            catch (Exception faultEx)
            {
                engineLogger.Log($"Internal error while faulting machine {machineIo.Id}: {faultEx.Message}");
            }
        }
    }

    /// <summary>
    /// Handles a message that isn't for a specific machine.
    /// </summary>
    /// <param name="message">The message.</param>
    private void HandleEngineMessage(IoMessage message)
    {
        switch (message)
        {
            case AddMachineIoMessage add:
                machines[add.Io.Id] = add.Io;
                break;

            case ShutdownMessage shutdown:
                foreach (MachineIo machineIo in machines.Values)
                    RunMachineSafely(machineIo, () => ShutDown(machineIo));
                stopping = true;
                shutdown.Completion.TrySetResult(Result.Success);
                break;
        }
    }

    /// <summary>
    /// Shuts a machine's boards down safely without an emergency stop: <see cref="CommandCode.PAUSE"/> discards their
    /// command buffers, then <see cref="CommandCode.HEATERS_OFF"/> and <see cref="CommandCode.MOTORS_DISABLE"/> turn
    /// everything off, so the boards are left paused rather than emergency stopped. Then disconnects the communicators.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void ShutDown(MachineIo machineIo)
    {
        // Sent unsequenced as well as through the link, because the communicators disconnect before any resend.
        CommandCode[] shutdown = [CommandCode.PAUSE, CommandCode.HEATERS_OFF, CommandCode.MOTORS_DISABLE];
        foreach (CommandCode code in shutdown)
            SendUnsequenced(machineIo, machineIo.Boards.Keys.Select(id => EncodeForBoard(id, code)));
        foreach (CommandCode code in shutdown)
            SendToAllBoards(machineIo, code);

        // The motors are disabled, so positions are lost, except those of axes that keep them.
        machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithAxesUnpowered().WithHeatersOff();
        DiscardEverything(machineIo);
        machineIo.Machine.LiveAdjustments.Clear();
        SetStatus(machineIo, MachineQueueStatus.Paused, MachineQueueStatus.Paused);
        machineIo.Machine.CurrentState.ResultMessageLogger.Log(
            "The engine was shut down: the boards are paused with their heaters off and motors disabled, and all axes must be homed again.");
        foreach (ICommunicator communicator in machineIo.Communicators.Values)
            communicator.Disconnect();
    }

    /// <summary>
    /// Handles a message for a specific machine.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="message">The message.</param>
    private void HandleMachineMessage(MachineIo machineIo, IoMessage message)
    {
        switch (message)
        {
            case AddBoardMessage add:
                {
                    // First contact: the board may still hold commands or faults from an earlier host run.
                    BoardIo boardIo = new(add.Communicator, HostClock.NowSeconds);
                    machineIo.Boards[add.Communicator.Id] = boardIo;
                    boardIo.SendImmediate(EncodeWithoutFields(CommandCode.RESET));
                    RequestIdentity(boardIo);
                    break;
                }

            case IdentifyBoardMessage identify:
                IdentifyBoard(machineIo, identify);
                break;

            case FrameReceivedMessage received:
                ProcessFrame(machineIo, received.Communicator, received.Content, received.ReceivedAt);
                break;

            case ReinitializeMessage reinitialize:
                StartReinitialization(machineIo, reinitialize.Completion);
                break;

            case InitializationFinishedMessage finished:
                FinishReinitialization(machineIo, finished.Result);
                break;

            case ReattachAttemptedMessage attempted:
                FinishReattachAttempt(machineIo, attempted);
                break;

            case PlannedCommandsMessage planned:
                // Commands planned before a pause, fault or emergency stop were discarded with everything else.
                if (planned.Generation != machineIo.Generation)
                    break;
                foreach (QueuedCommand queuedCommand in planned.Commands)
                {
                    machineIo.ReadyToSend.Enqueue(queuedCommand);
                    machineIo.AddUnresolved(queuedCommand);
                }
                machineIo.LastAcceptedBatchId = planned.BatchId;
                break;

            case PlanFailedMessage failed:
                if (failed.Generation != machineIo.Generation)
                    break;
                if (failed.FaultType is FaultType.CommandInvalid or FaultType.ScriptFailed)
                {
                    // Commands already planned still run; only planning stops.
                    LatchFault(machineIo, failed.FaultType, failed.Message);
                    SetStatus(machineIo, MachineQueueStatus.Stopped, machineIo.SendStatus);
                }
                else
                    Fault(machineIo, null, failed.FaultType, failed.Message);
                break;

            case PlannerIdleMessage idle:
                // A replan after a speed factor change discards nothing for good, so the caller keeps waiting.
                if (idle.Generation != machineIo.Generation && idle.Generation >= machineIo.LastDiscardGeneration &&
                    machineIo.GetStatus() == MachineQueueStatus.Running)
                    planner?.Post(new WaitForCompletionMessage(machineIo.Id, idle.Completion, idle.FrameId));
                else if (idle.Generation != machineIo.Generation || machineIo.GetStatus() != MachineQueueStatus.Running)
                    idle.Completion.TrySetResult(new InvalidOperationException(
                        $"Not every command completed: the machine is {machineIo.GetStatus()}."));
                else
                    machineIo.CompletionWaiters.Add(idle.Completion);
                break;

            // Clearing faults waits for the boards' steppers to stop, so the axes are where they stopped.
            case SendImmediateMessage immediate when immediate.Command.HostAction == ImmediateHostAction.ClearFaults &&
                machineIo.BoardsYetToStop.Count > 0:
                machineIo.DeferredClears.Add(immediate);
                break;

            case SendImmediateMessage immediate:
                immediate.Completion.TrySetResult(SendImmediate(machineIo, immediate.Command, immediate.Messages));
                break;

            case EmergencyStopSentMessage emergencyStop:
                // Sent again through the links, in case the unsequenced frames were lost.
                foreach (BoardMessage stop in emergencyStop.Messages)
                    if (machineIo.Boards.TryGetValue(stop.CommunicatorId, out BoardIo? stopBoard))
                        SendImmediateNow(stopBoard, stop.Bytes.AsSpan());
                ApplyEmergencyStop(machineIo, "Emergency stop sent");
                if (emergencyStop.Failures.Count > 0)
                {
                    string error = $"Emergency stop could not be sent to: {string.Join(", ", emergencyStop.Failures)}.";
                    machineIo.Machine.CurrentState.ResultMessageLogger.Log($"Error: {error}");
                    emergencyStop.Completion.TrySetResult(new Exception(error));
                }
                else
                    emergencyStop.Completion.TrySetResult(Result.Success);
                break;
        }
    }

    /// <summary>
    /// Keeps the clocks synchronized, runs the watchdogs, queues what fits in the boards' buffers, transmits what the
    /// links have due and completes <see cref="EpsilonEngine.WhenAllCommandsComplete"/> calls whose commands have all
    /// resolved.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void ServiceMachine(MachineIo machineIo)
    {
        MaintainClockSync(machineIo);
        CheckCommunicationHold(machineIo);
        CheckWatchdogs(machineIo);
        SendSomeQueuedCommands(machineIo);
        CheckRecoveryDeadlines(machineIo);
        TransmitToBoards(machineIo);
        machineIo.PublishRunTime();

        if (machineIo.CompletionWaiters.Count > 0 && machineIo.IsIdle)
        {
            foreach (TaskCompletionSource<Result> completion in machineIo.CompletionWaiters)
                completion.TrySetResult(Result.Success);
            machineIo.CompletionWaiters.Clear();
        }
    }

    /// <summary>
    /// Handles a frame received from a board: runs it through the board's link, treats a new link session from the
    /// board as a restart, brings a lost board back, and handles the frame's message.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="communicator">The communicator the frame came from.</param>
    /// <param name="content">The frame's content, or null for a frame that failed its checks.</param>
    /// <param name="receivedAt">Host time the frame arrived, in seconds.</param>
    private void ProcessFrame(MachineIo machineIo, ICommunicator communicator, byte[]? content, double receivedAt)
    {
        if (!machineIo.Boards.TryGetValue(communicator.Id, out BoardIo? boardIo))
            return;

        BoardReceipt receipt = boardIo.Receive(content, HostClock.NowSeconds);
        if (content is null)
            return;

        boardIo.LastHeardAt = HostClock.NowSeconds;
        MachineStatePredicted machine = machineIo.Machine.CurrentState;
        string source = machine.Entities.Boards.TryGetValue(communicator.BoardId, out Board? board)
            ? $"{machine.Name} (board {board.Id})"
            : $"{machine.Name} (communicator {communicator.Id})";

        // Only a board that restarted starts a link session on its own. Otherwise a clock sync response says whether
        // the board rebooted, so it decides how a lost board rejoins.
        if (receipt.SessionReset)
            BoardRestarted(machineIo, boardIo, source, "the board restarted (it started a new link session)");
        else if (boardIo.IsLost && !receipt.Messages.Any(message =>
            message.IsSuccess && message.Value.Definition.Code == (byte)CommandCode.CLOCK_SYNC_RESPONSE))
            Reconnected(machineIo, boardIo, source);

        foreach (Result<DecodedMessage> message in receipt.Messages)
        {
            if (message.IsError)
                machineIo.Machine.CurrentState.ResultMessageLogger.Log($"Invalid message from {source}: {message.Exception.Message}");
            else
                ProcessMessage(machineIo, boardIo, message.Value, receivedAt, source);
        }
    }

    /// <summary>
    /// Handles a message received from a board.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board the message came from.</param>
    /// <param name="message">The decoded message.</param>
    /// <param name="receivedAt">Host time its frame arrived, in seconds.</param>
    /// <param name="source">Description of the sender, for the log.</param>
    private void ProcessMessage(MachineIo machineIo, BoardIo boardIo, DecodedMessage message, double receivedAt, string source)
    {
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        switch ((CommandCode)message.Definition.Code)
        {
            case CommandCode.DISPLAY_TEXT:
                logger.Log($"Message from {source}:\n\t{message.Text("text")}.");
                break;

            case CommandCode.COMMAND_RESULT:
                {
                    ulong number = boardIo.ExtendCommandNumber((ushort)message["command"].Bits);
                    Result<CommandOutcome> outcome = CommandOutcome.FromMessage(boardIo.Communicator.Id, number, message);
                    if (outcome.IsError)
                    {
                        logger.Log($"Invalid result for command {number} from {source}: {outcome.Exception.Message}");
                        return;
                    }
                    CompleteMessage(machineIo, boardIo, outcome.Value, source);
                    break;
                }

            case CommandCode.PROGRESS:
                ProcessProgress(machineIo, boardIo, message, source);
                break;

            case CommandCode.IDENTIFY_RESPONSE:
                ProcessIdentifyResponse(machineIo, boardIo, message, source);
                break;

            case CommandCode.PIN_LIST:
                {
                    IEnumerable<BoardPin> pins = message.Entries("pins").Select((pin, index) => new BoardPin(
                        (byte)((int)message["first_pin"].Bits + index), System.Text.Encoding.UTF8.GetString(pin[0].Data.AsSpan()), (PinCapabilities)pin[1].Bits));
                    if (boardIo.AddPins((int)message["first_pin"].Bits, pins))
                        FinishIdentity(machineIo, boardIo, source);
                    break;
                }

            case CommandCode.CLOCK_SYNC_RESPONSE:
                {
                    double? sentAt = boardIo.ClockSync.RequestSentAt;
                    boardIo.ClockSync.RequestSentAt = null;

                    // Answering clock sync makes the board's silence meaningful from now on.
                    boardIo.HeartbeatArmed = true;
                    if (CheckRestart(machineIo, boardIo, (uint)message["restart_id"].Bits,
                        message["communication_timed_out"].Bits != 0, source))
                        return;
                    if (boardIo.IsLost)
                    {
                        Reconnected(machineIo, boardIo, source);
                        return;
                    }

                    if (sentAt is double requestSentAt)
                    {
                        bool wasFitted = boardIo.ClockSync.IsFitted;
                        boardIo.ClockSync.AddSample(requestSentAt, receivedAt, message["tick"].Bits);
                        if (!wasFitted && boardIo.ClockSync.IsFitted)
                            LogClockSynced(machineIo, boardIo.ClockSync, source);
                    }
                    break;
                }

            case CommandCode.PIN_CHANGED:
                    ProcessPinChanged(machineIo, boardIo, message, receivedAt, source);
                    break;

            case CommandCode.TEMPERATURES:
                ProcessTemperatures(machineIo, boardIo, message);
                break;

            case CommandCode.STEPPER_POSITIONS:
                boardIo.ReportedMicrosteps = message.Entries("steppers")
                    .ToDictionary(entry => (byte)entry[0].Bits, entry => (long)entry[1].Bits);
                break;

            case CommandCode.FAULT_REPORT:
                {
                    Result<FaultReport> report = FaultReport.FromMessage(message);
                    if (report.IsError)
                    {
                        logger.Log($"Invalid fault report from {source}: {report.Exception.Message}");
                        return;
                    }
                    ProcessFaultReport(machineIo, boardIo, report.Value!, source);
                    break;
                }

            case CommandCode.STATUS_REPORT:
                {
                    Result<BoardStatus> status = BoardStatus.FromMessage(
                        machineIo.Id, boardIo.Communicator.Id, message, boardIo.ExtendCommandNumber);
                    if (status.IsError)
                    {
                        logger.Log($"Invalid status report from {source}: {status.Exception.Message}");
                        return;
                    }
                    ProcessBoardStatus(machineIo, boardIo, status.Value, source);
                    break;
                }

            case CommandCode.ERROR:
                // TODO: require board restart?
                logger.Log($"Error on {source}: {message}.");
                break;

            default:
                logger.Log($"Unexpected {message.Definition.Name} message received from {source}.");
                break;
        }
    }

    /// <summary>
    /// Answers <see cref="EpsilonEngine.IdentifyBoardAsync"/>: at once if the board is identified, otherwise once it
    /// is (asking it if nobody has yet).
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="message">The request.</param>
    private static void IdentifyBoard(MachineIo machineIo, IdentifyBoardMessage message)
    {
        if (!machineIo.Boards.TryGetValue(message.CommunicatorId, out BoardIo? boardIo))
        {
            // A detached board answers with what it was, so a rebuild can add it again while it is unplugged.
            message.Completion.TrySetResult(
                machineIo.DetachedBoards.TryGetValue(message.CommunicatorId, out BoardIo? detached) && detached.Identity is BoardIdentity known
                    ? known
                    : new ArgumentException($"Machine {machineIo.Id} has no communicator {message.CommunicatorId}."));
            return;
        }
        if (boardIo.Identity is BoardIdentity identity)
        {
            message.Completion.TrySetResult(boardIo.ProtocolMismatch ? identity.CheckCompatible().Exception! : identity);
            return;
        }
        boardIo.IdentifyWaiters.Add(message.Completion);
        RequestIdentity(boardIo);
    }

    /// <summary>
    /// Sends <see cref="CommandCode.IDENTIFY"/> to a board unless one is already unanswered.
    /// </summary>
    /// <param name="boardIo">The board.</param>
    private static void RequestIdentity(BoardIo boardIo)
    {
        if (boardIo.IdentifyRequested)
            return;
        boardIo.IdentifyRequested = boardIo.SendImmediate(EncodeWithoutFields(CommandCode.IDENTIFY));
    }

    /// <summary>
    /// Handles an <see cref="CommandCode.IDENTIFY_RESPONSE"/>: checks the restart id like a clock sync response does,
    /// then starts collecting the identity; the pins follow in <see cref="CommandCode.PIN_LIST"/>s.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board the message came from.</param>
    /// <param name="message">The decoded message.</param>
    /// <param name="source">Description of the sender, for the log.</param>
    private void ProcessIdentifyResponse(MachineIo machineIo, BoardIo boardIo, DecodedMessage message, string source)
    {
        if (CheckRestart(machineIo, boardIo, (uint)message["restart_id"].Bits, timeoutFired: false, source))
            return;

        BoardIdentity withoutPins = new(
            message.Text("board"),
            (uint)message["firmware_version"].Bits,
            (uint)message["schema_hash"].Bits,
            (uint)message["restart_id"].Bits,
            UnitsNet.Frequency.FromHertz((double)message["clock_frequency"].Bits),
            (uint)Math.Min(message["command_buffer_bytes"].Bits, uint.MaxValue),
            message["unique_id"].Data,
            []);
        if (boardIo.StartIdentity(withoutPins, (int)Math.Min(message["pin_count"].Bits, byte.MaxValue + 1)))
            FinishIdentity(machineIo, boardIo, source);
    }

    /// <summary>
    /// Called once a board's whole identity has arrived: checks that it speaks this host's protocol (otherwise the
    /// machine stops with <see cref="FaultType.ProtocolMismatch"/>) and answers whoever is waiting for it.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board.</param>
    /// <param name="source">Description of the board, for the log.</param>
    private void FinishIdentity(MachineIo machineIo, BoardIo boardIo, string source)
    {
        BoardIdentity identity = boardIo.Identity!;
        boardIo.IdentifyRequested = false;
        Result compatible = identity.CheckCompatible();
        boardIo.ProtocolMismatch = compatible.IsError;
        if (compatible.IsError)
            Fault(machineIo, null, FaultType.ProtocolMismatch, compatible.Exception!.Message);
        else
            machineIo.Machine.CurrentState.ResultMessageLogger.Log(
                $"{source} is a '{identity.BoardName}' with {identity.Pins.Count} pins, a {identity.ClockFrequency.Megahertz:0.###} MHz clock and a {identity.CommandBufferBytes} byte command buffer.");

        foreach (TaskCompletionSource<Result<BoardIdentity>> waiter in boardIo.IdentifyWaiters)
            waiter.TrySetResult(compatible.IsError ? compatible.Exception! : identity);
        boardIo.IdentifyWaiters.Clear();

        if (compatible.IsSuccess && machineIo.Reattaching is { Attached: true } reattaching &&
            reattaching.CommunicatorId == boardIo.Communicator.Id)
            CheckReattachedBoard(machineIo, reattaching, identity);
    }

    /// <summary>
    /// Handles a <see cref="CommandCode.PROGRESS"/>: frees the board's buffer space and completes the commands it
    /// finished. A conditional command's <see cref="CommandCode.COMMAND_RESULT"/> always comes before the progress that
    /// covers it, so one still waiting for its result has failed.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board the message came from.</param>
    /// <param name="message">The decoded message.</param>
    /// <param name="source">Description of the sender, for the log.</param>
    private void ProcessProgress(MachineIo machineIo, BoardIo boardIo, DecodedMessage message, string source)
    {
        ulong finishedTick = message["finished_tick"].Bits;
        List<ulong> finished = [.. boardIo.RecordProgress(message["any_finished"].Bits != 0,
            (ushort)message["last_finished"].Bits, (uint)message["bytes_freed"].Bits)];
        foreach (ulong number in finished)
        {
            // Commands the host already discarded (after a pause or fault) aren't in flight.
            if (!boardIo.InFlightByNumber.TryGetValue(number, out InFlightCommand? inFlightCommand))
                continue;
            CommandOutcomeStatus status = inFlightCommand.QueuedCommand.Command is IConditionalCommand
                ? CommandOutcomeStatus.Failed
                : CommandOutcomeStatus.Success;
            if (status == CommandOutcomeStatus.Failed)
                machineIo.Machine.CurrentState.ResultMessageLogger.Log(
                    $"Command {number} on {source} finished without reporting its result.");
            CompleteMessage(machineIo, boardIo, new CommandOutcome(boardIo.Communicator.Id, number, status, finishedTick, []), source);
        }
    }

    /// <summary>
    /// Records that a board finished its message of a command and resolves any commands that are now complete.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board the message came from.</param>
    /// <param name="outcome">The reported result.</param>
    /// <param name="source">Description of the sender, for the log.</param>
    private void CompleteMessage(MachineIo machineIo, BoardIo boardIo, CommandOutcome outcome, string source)
    {
        if (!boardIo.InFlightByNumber.Remove(outcome.CommandNumber, out InFlightCommand? inFlightCommand))
        {
            // After a stop or pause, completions for discarded commands can still arrive.
            if (machineIo.SendStatus is MachineQueueStatus.Running or MachineQueueStatus.Pausing)
                machineIo.Machine.CurrentState.ResultMessageLogger.Log(
                    $"Warning: Command {outcome.CommandNumber} completed on {source} but no command with that number was in flight.");
            return;
        }

        inFlightCommand.Complete(outcome);
        ResolveCompletedCommands(machineIo);
    }

    /// <summary>
    /// Resolves completed commands from the front of <see cref="MachineIo.InFlight"/>, applying their resultant
    /// machines in order. Stops at the first command that isn't complete.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void ResolveCompletedCommands(MachineIo machineIo)
    {
        while (machineIo.InFlight.Count > 0 && machineIo.InFlight[0].IsComplete)
        {
            InFlightCommand inFlightCommand = machineIo.InFlight[0];
            QueuedCommand queuedCommand = inFlightCommand.QueuedCommand;
            Debug.Assert(queuedCommand.ResultantMachine is not null);

            CommandOutcome? failedOutcome = inFlightCommand.Outcomes.Values
                .FirstOrDefault(outcome => outcome.Status != CommandOutcomeStatus.Success);
            if (failedOutcome is not null)
            {
                string boardName = machineIo.Communicators.TryGetValue(failedOutcome.CommunicatorId, out ICommunicator? communicator)
                    ? $"'{communicator.Name}'"
                    : $"communicator {failedOutcome.CommunicatorId}";
                Fault(machineIo, queuedCommand, FaultType.CommandFailed, $"{boardName} reported {failedOutcome.Status}");
                return;
            }

            MachineStatePredicted resolvedMachine = queuedCommand.ResultantMachine;
            if (queuedCommand.Command is IConditionalCommand conditionalCommand)
            {
                Result<MachineStatePredicted> result = conditionalCommand.Resolve(queuedCommand, inFlightCommand.Outcomes);
                if (result.IsError)
                {
                    Fault(machineIo, queuedCommand, FaultType.CommandFailed, result.Exception.Message);
                    return;
                }

                resolvedMachine = result.Value;
                UpdateScheduleAfterConditional(machineIo, inFlightCommand);

                // Planning can continue now that the machine after the barrier is known.
                if (!conditionalCommand.IsResultPredictable)
                    planner?.Post(new BarrierResolvedMessage(machineIo.Id, queuedCommand, resolvedMachine, machineIo.Generation));
            }
            else if (queuedCommand.Command is RunScriptCommand or PauseQueueableCommand)
            {
                // Everything before the call (or the pause) has run: the planner starts the script, or carries on
                // planning behind the pause.
                planner?.Post(new BarrierResolvedMessage(machineIo.Id, queuedCommand, resolvedMachine, machineIo.Generation));
            }

            machineIo.InFlight.RemoveAt(0);
            machineIo.CountResolved(queuedCommand);
            TrackSteppers(machineIo, queuedCommand, inFlightCommand, resolvedMachine);
            ToolKey? oldTool = machineIo.Machine.CurrentState.ActiveToolId;
            IImmutableSet<EntityKey> oldInactive = machineIo.Machine.CurrentState.InactiveEntities;
            machineIo.Machine.CurrentState = resolvedMachine;
            if (queuedCommand.Command is not TrajectorySlice)
            {
                RecordOutputs(machineIo, queuedCommand.Messages, CommandCode.QUEUED_SET_PIN_OUTPUT);
                machineIo.PublishEvent(new CommandResolvedEvent(queuedCommand with { ResultantMachine = resolvedMachine }));
            }
            PublishActiveToolChange(machineIo, oldTool);
            ApplyActivityChange(machineIo, queuedCommand, oldInactive);

            // Last, because a pause changes what is in flight.
            if (queuedCommand.Command is IQueuedImmediateCommand queuedImmediate)
                SendWhenReached(machineIo, queuedImmediate);
        }
    }

    /// <summary>
    /// Publishes an <see cref="ActiveToolChangedEvent"/> if a command that just resolved changed the active tool.
    /// </summary>
    /// <param name="machineIo">The machine, with the resolved command's state as its current state.</param>
    /// <param name="oldTool">The active tool before the command.</param>
    private static void PublishActiveToolChange(MachineIo machineIo, ToolKey? oldTool)
    {
        ToolKey? newTool = machineIo.Machine.CurrentState.ActiveToolId;
        if (newTool != oldTool)
            machineIo.PublishEvent(new ActiveToolChangedEvent(oldTool, newTool));
    }

    /// <summary>
    /// After a command resolved: closes the communicators of the boards it detached and publishes an
    /// <see cref="EntitiesActivityChangedEvent"/> if it changed which entities are inactive.
    /// </summary>
    /// <param name="machineIo">The machine, with the resolved command's state as its current state.</param>
    /// <param name="queuedCommand">The command.</param>
    /// <param name="oldInactive">The inactive entities before it.</param>
    private static void ApplyActivityChange(MachineIo machineIo, QueuedCommand queuedCommand, IImmutableSet<EntityKey> oldInactive)
    {
        IImmutableSet<EntityKey> inactive = machineIo.Machine.CurrentState.InactiveEntities;
        if (ReferenceEquals(inactive, oldInactive))
            return;
        foreach (uint communicatorId in SetEntitiesActiveCommand.DetachedCommunicators(queuedCommand))
            if (machineIo.Detach(communicatorId) is BoardIo boardIo)
                machineIo.Machine.CurrentState.ResultMessageLogger.Log(
                    $"Detached '{boardIo.Communicator.Name}': its heaters, outputs and motors are off and its connection is closed.");
        if (!inactive.SetEquals(oldInactive))
            machineIo.PublishEvent(new EntitiesActivityChangedEvent(inactive.Except(oldInactive), oldInactive.Except(inactive)));
    }

    /// <summary>
    /// Sends the immediate command of an <see cref="IQueuedImmediateCommand"/> that just resolved, so it acts once
    /// everything queued before it has run. A failure is logged: the command was checked when it was planned, so it
    /// only fails if the machine changed since (it stopped, say).
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="command">The command that resolved.</param>
    private void SendWhenReached(MachineIo machineIo, IQueuedImmediateCommand command)
    {
        IImmediateCommand immediate = command.Immediate;
        ImmediateCommandContext context = new(
            machineIo.Machine.CurrentState,
            [.. machineIo.Communicators.Keys.Order()],
            machineIo.Machine.LiveAdjustments);
        Result<IImmutableList<BoardMessage>> messages = immediate.CreateMessages(context);
        Result sent = messages.IsError ? messages.Exception : SendImmediate(machineIo, immediate, messages.Value!);
        if (sent.IsError)
            machineIo.Machine.CurrentState.ResultMessageLogger.Log(
                $"Error: '{command.Description}'{(command.Source is CommandSource source ? $" ({source})" : "")} couldn't be done: {sent.Exception.Message}");
    }

    /// <summary>
    /// Updates the board steppers' counts and origins for a command that just resolved (see
    /// <see cref="MachineIo.StepperSubsteps"/> and <see cref="MachineIo.StepperOrigins"/>).
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="queuedCommand">The command.</param>
    /// <param name="inFlightCommand">Its outcomes on the boards.</param>
    /// <param name="resolvedMachine">The machine after it.</param>
    private static void TrackSteppers(MachineIo machineIo, QueuedCommand queuedCommand, InFlightCommand inFlightCommand,
        MachineStatePredicted resolvedMachine)
    {
        foreach (BoardMessage boardMessage in queuedCommand.Messages)
        {
            StepperPositions.Track(machineIo.StepperSubsteps, boardMessage);
            // A stepper set up again counts from 0 somewhere unknown until it moves or is homed.
            if (boardMessage.Bytes.Length > 1 && boardMessage.Bytes[0] == (byte)CommandCode.CONFIG_STEPPER)
                machineIo.StepperOrigins.Remove((boardMessage.CommunicatorId, boardMessage.Bytes[1]));
        }

        if (queuedCommand.StepperSubstepsAtEnd is { } ends)
            foreach (((uint, byte) key, long end) in ends)
                if (machineIo.StepperSubsteps.TryGetValue(key, out long count))
                    machineIo.StepperOrigins[key] = end - count;

        if (queuedCommand.Command is MoveIntoEndstopsCommand or ProbeCommand)
        {
            if (queuedCommand.Command is ProbeCommand)
                StepperPositions.TrackProbe(machineIo.StepperSubsteps, inFlightCommand.Outcomes);
            else
                StepperPositions.TrackHoming(machineIo.StepperSubsteps, inFlightCommand.Outcomes);
            // Homing and probing end at rest, so the axes say where the steppers are.
            Result<Dictionary<(uint CommunicatorId, byte Stepper), double>> host = StepperPositions.HostSubsteps(resolvedMachine);
            if (host.IsSuccess)
                foreach (((uint, byte) key, double substeps) in host.Value!)
                    if (machineIo.StepperSubsteps.TryGetValue(key, out long count))
                        machineIo.StepperOrigins[key] = substeps - count;
        }
    }

    /// <summary>
    /// Stops the machine after a sent command failed: the other boards are paused (which discards their buffers),
    /// every unresolved command is discarded and the machine waits for a <see cref="ClearFaultsImmediateCommand"/>.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="failedCommand">The command that failed, or null if the fault isn't caused by a specific command.</param>
    /// <param name="faultType">The kind of fault, latched in <see cref="Machine.Faults"/>.</param>
    /// <param name="message">Why the machine faulted, for the log.</param>
    private void Fault(MachineIo machineIo, QueuedCommand? failedCommand, FaultType faultType, string message)
    {
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        LatchFault(machineIo, faultType, message);
        if (failedCommand is not null)
        {
            logger.Log(Helper.GetFormattedDisplayMessage(failedCommand.Command, ErrorLevel.Error, message));
            machineIo.PublishEvent(new CommandFailedEvent(failedCommand, message));
        }
        else
            logger.Log($"Error: {message}.");

        logger.Log("Machine stopped and all queued commands were discarded. Clear faults to continue.");

        // A lost board may run what it holds of the discarded commands before its PAUSE reaches it. Where its steppers
        // end up is read when it returns; which commands spanning several boards it ran is checked then too.
        bool uncertain = false;
        foreach (BoardIo boardIo in machineIo.Boards.Values.Where(boardIo => boardIo.IsLost))
            if (machineIo.InFlight.Any(command => SendsTo(command, boardIo)))
            {
                boardIo.PositionsUncertain = true;
                uncertain = true;
            }
        if (uncertain)
            foreach (InFlightCommand command in machineIo.InFlight)
                if (InterruptedCommand.From(command) is InterruptedCommand interrupted)
                    machineIo.InterruptedCommands.Add(interrupted);

        SendToAllBoards(machineIo, CommandCode.PAUSE);
        DiscardEverything(machineIo);
        SetStatus(machineIo, MachineQueueStatus.Stopped, MachineQueueStatus.Stopped);

        // Each board answers the pause with its steppers' positions once they are at rest (after any stop tail).
        foreach (BoardIo boardIo in machineIo.Boards.Values.Where(boardIo => !boardIo.IsLost))
        {
            boardIo.ReportedMicrosteps = null;
            machineIo.BoardsYetToStop.Add(boardIo.Communicator.Id);
        }
    }

    /// <summary>
    /// Called once every board has reported its steppers at rest after a fault: moves the axes to where the steppers
    /// stopped, plans again from there, and runs the <see cref="MachineIo.DeferredClears"/>.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void FinishStop(MachineIo machineIo)
    {
        List<SendImmediateMessage> deferred = [.. machineIo.DeferredClears];
        machineIo.DeferredClears.Clear();
        if (machineIo.SendStatus is MachineQueueStatus.Stopped or MachineQueueStatus.Paused && machineIo.InFlight.Count <= 0)
        {
            if (!CorrectPositions(machineIo))
                machineIo.Machine.CurrentState.ResultMessageLogger.Log(
                    "Error: couldn't work out where the axes stopped, so all axes must be homed again.");
            if (!machineIo.Boards.Values.Any(boardIo => boardIo.IsLost))
                CheckInterruptedCommands(machineIo);
            DiscardEverything(machineIo);
        }

        foreach (SendImmediateMessage immediate in deferred)
            immediate.Completion.TrySetResult(SendImmediate(machineIo, immediate.Command, immediate.Messages));
    }

    /// <summary>
    /// Once every board is back and at rest after a fault that happened while one was lost: checks whether the boards
    /// finished different amounts of a command spanning several of them (the lost one may have run on alone), and if
    /// so latches <see cref="FaultType.PathInterrupted"/>. Positions are already where the steppers are.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void CheckInterruptedCommands(MachineIo machineIo)
    {
        List<InterruptedCommand> split = [.. machineIo.InterruptedCommands.Where(command => command.IsSplit(id =>
            machineIo.Boards.TryGetValue(id, out BoardIo? boardIo) ? boardIo.LastFinishedReported : null))];
        machineIo.InterruptedCommands.Clear();
        if (split.Count <= 0)
            return;

        LatchFault(machineIo, FaultType.PathInterrupted,
            $"the boards finished different parts of {split.Count} command(s) spanning several boards, starting with " +
            $"'{split[0].Description}'");
        machineIo.Machine.CurrentState.ResultMessageLogger.Log(
            "Error: a board that was lost ran part of a command on its own, so the machine didn't follow the planned path. " +
            "The axes are where the steppers stopped; check the machine before clearing faults.");
    }

    /// <summary>
    /// Moves the axes of <see cref="Machine.CurrentState"/> to where the boards' steppers are, from their last
    /// <c>STEPPER_POSITIONS</c> and <see cref="MachineIo.StepperSubsteps"/> (see <see cref="StepperPositions"/>).
    /// Only steppers whose setup has resolved are counted. If the kinematics fail, every axis is unhomed and
    /// <see cref="FaultType.PositionLost"/> is latched.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <returns>False if the positions couldn't be worked out.</returns>
    private bool CorrectPositions(MachineIo machineIo)
    {
        Result<Dictionary<(uint CommunicatorId, byte Stepper), double>> planned = StepperPositions.HostSubsteps(machineIo.Machine.CurrentState);
        Dictionary<(uint CommunicatorId, byte Stepper), double> positions = [];
        foreach (BoardIo boardIo in machineIo.Boards.Values)
        {
            if (boardIo.ReportedMicrosteps is not IReadOnlyDictionary<byte, long> reported)
                continue;
            // Used once, so a later stop waits for a report made after it.
            boardIo.ReportedMicrosteps = null;
            foreach ((byte stepper, long microstep) in reported)
            {
                (uint, byte) key = (boardIo.Communicator.Id, stepper);
                if (!machineIo.StepperSubsteps.TryGetValue(key, out long tracked))
                    continue;
                // At rest a stepper is on a whole microstep, even if its last command ended between two. Without an
                // origin (it hasn't moved since it was set up), the axes say where it was at its tracked count.
                long substep = microstep * CurveFitter.SUBSTEPS_PER_MICROSTEP;
                if (!machineIo.StepperOrigins.TryGetValue(key, out double origin))
                {
                    if (!planned.IsSuccess || !planned.Value!.TryGetValue(key, out double plannedSubsteps))
                    {
                        machineIo.StepperSubsteps[key] = substep;
                        continue;
                    }
                    origin = plannedSubsteps - tracked;
                    machineIo.StepperOrigins[key] = origin;
                }
                positions[key] = origin + substep;
                machineIo.StepperSubsteps[key] = substep;
            }
        }
        if (positions.Count <= 0)
            return true;

        Result<MachineStatePredicted> corrected = StepperPositions.Apply(machineIo.Machine.CurrentState, positions);
        if (corrected.IsError)
        {
            machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithAllAxesUnhomed();
            LatchFault(machineIo, FaultType.PositionLost, $"Couldn't work out where the axes stopped: {corrected.Exception.Message}");
            return false;
        }

        machineIo.Machine.CurrentState = corrected.Value;
        return true;
    }

    /// <summary>
    /// Discards every unresolved command and tells the <see cref="Planner"/> to discard its planned commands too and
    /// plan again from <see cref="Machine.CurrentState"/>.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void DiscardEverything(MachineIo machineIo)
    {
        machineIo.DiscardUnresolvedCommands(HostClock.NowSeconds);
        planner?.Post(new ResetToMessage(
            machineIo.Id, machineIo.Machine.CurrentState, machineIo.Generation, null, machineIo.LastAcceptedBatchId));
    }

    /// <summary>
    /// Stops the machine at a command that couldn't be sent, when no board has received any of it.
    /// The commands already sent before it still finish; the failed command and everything planned after it are
    /// discarded, and the <see cref="Planner"/> plans again from the state predicted after the last sent command.
    /// Faults can be cleared once the sent commands have finished.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="failedCommand">The front command of <see cref="MachineIo.ReadyToSend"/>, which couldn't be sent.</param>
    /// <param name="faultType">The kind of fault, latched in <see cref="Machine.Faults"/>.</param>
    /// <param name="message">Why the command couldn't be sent, for the log.</param>
    private void StopBeforeCommand(MachineIo machineIo, QueuedCommand failedCommand, FaultType faultType, string message)
    {
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;

        if (machineIo.CommandBeingSent is InFlightCommand commandBeingSent)
            machineIo.InFlight.Remove(commandBeingSent);
        machineIo.DiscardUnsentCommands();

        LatchFault(machineIo, faultType, message);
        logger.Log(Helper.GetFormattedDisplayMessage(failedCommand.Command, ErrorLevel.Error, message));
        machineIo.PublishEvent(new CommandFailedEvent(failedCommand, message));

        MachineStatePredicted lastSent = machineIo.InFlight.Count > 0
            ? machineIo.InFlight[^1].QueuedCommand.ResultantMachine!
            : machineIo.Machine.CurrentState;
        planner?.Post(new ResetToMessage(machineIo.Id, lastSent, machineIo.Generation, null, machineIo.LastAcceptedBatchId));

        // Sending keeps running so the commands already sent resolve and are watched by the watchdog.
        SetStatus(machineIo, MachineQueueStatus.Stopped, machineIo.SendStatus);
        logger.Log("Machine stopped. Commands sent before this one will finish; everything after it was discarded. " +
            "Clear faults once they have finished to continue.");
    }

    /// <summary>
    /// Cancels commands that would run on some boards but not on others. A command must be on every one of its boards
    /// <see cref="Constants.RECOVERY_DEADLINE_SECONDS"/> before it is due (or, if its start time isn't known, as long as
    /// its board isn't lost). If a board hasn't acknowledged it by then, it and everything after it are cancelled on
    /// every board (<see cref="CancelFrom"/>). Until then a board that went quiet can come back and lose nothing.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void CheckRecoveryDeadlines(MachineIo machineIo)
    {
        if (machineIo.InFlight.Count == 0)
            return;

        double now = HostClock.NowSeconds;
        int cancelFrom = int.MaxValue;
        BoardIo? lateBoard = null;
        foreach (BoardIo boardIo in machineIo.Boards.Values)
        {
            if (FirstCommandNotHeld(machineIo, boardIo) is not InFlightCommand command)
                continue;

            bool due = double.IsNaN(command.StartsAt)
                ? boardIo.IsLost
                : now >= command.StartsAt - Constants.RECOVERY_DEADLINE_SECONDS;
            int index = due ? machineIo.InFlight.IndexOf(command) : -1;
            if (index >= 0 && index < cancelFrom)
            {
                cancelFrom = index;
                lateBoard = boardIo;
            }
        }

        if (lateBoard is not null)
            CancelFrom(machineIo, cancelFrom, lateBoard);
    }

    /// <summary>
    /// Finds the first in-flight command a board doesn't surely hold: one with a frame it hasn't acknowledged, or a
    /// message not yet handed to its link.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board.</param>
    /// <returns>The command, or null if the board holds every command sent to it.</returns>
    private static InFlightCommand? FirstCommandNotHeld(MachineIo machineIo, BoardIo boardIo)
    {
        ulong held = boardIo.CommandsHeld;
        if (held < boardIo.CommandsSent)
        {
            if (boardIo.InFlightByNumber.TryGetValue(held, out InFlightCommand? command))
                return command;

            // That one finished or was cancelled; the next one still tracked is the first not held.
            InFlightCommand? first = null;
            ulong firstNumber = ulong.MaxValue;
            foreach ((ulong number, InFlightCommand tracked) in boardIo.InFlightByNumber)
            {
                if (number >= held && number < firstNumber)
                {
                    firstNumber = number;
                    first = tracked;
                }
            }
            if (first is not null)
                return first;
        }

        uint id = boardIo.Communicator.Id;
        return machineIo.CommandBeingSent is InFlightCommand beingSent &&
            machineIo.MessagesReadyToSend.Any(message => message.CommunicatorId == id)
            ? beingSent
            : null;
    }

    /// <summary>
    /// Cancels an in-flight command and everything after it on every board (<see cref="CommandCode.CANCEL_FROM"/>),
    /// because a board didn't get it in time. The commands before it still run on every board, so all of them stop
    /// after the same command, keeping their positions. The machine latches
    /// <see cref="FaultType.CommunicationFailed"/> and the <see cref="Planner"/> plans again from the state after the
    /// last command kept. Faults can be cleared once those have finished and every board is connected.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="index">Index in <see cref="MachineIo.InFlight"/> of the first command to cancel.</param>
    /// <param name="lateBoard">The board that didn't get it in time.</param>
    /// <exception cref="InvalidOperationException"><see cref="CommandCode.CANCEL_FROM"/> can't be encoded.</exception>
    private void CancelFrom(MachineIo machineIo, int index, BoardIo lateBoard)
    {
        double now = HostClock.NowSeconds;
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        InFlightCommand first = machineIo.InFlight[index];
        HashSet<InFlightCommand> cancelled = [.. machineIo.InFlight.Skip(index)];

        foreach (BoardIo boardIo in machineIo.Boards.Values)
        {
            List<ulong> numbers = [.. boardIo.InFlightByNumber
                .Where(entry => cancelled.Contains(entry.Value))
                .Select(entry => entry.Key)];
            if (numbers.Count == 0)
                continue;
            foreach (ulong number in numbers)
                boardIo.InFlightByNumber.Remove(number);

            Result<byte[]> message = CommunicationSchema.Encode(nameof(CommandCode.CANCEL_FROM),
                (ushort)numbers.Min(), (ushort)boardIo.CommandsSent);
            if (message.IsError)
                throw new InvalidOperationException($"{CommandCode.CANCEL_FROM} can't be encoded: {message.Exception.Message}");

            // Ahead of the cancelled commands' frames, which may still be on their way (CANCEL_FROM is harmless to repeat).
            boardIo.SendImmediateAhead(message.Value);
            if (!boardIo.IsLost)
                boardIo.Transmit(now);
        }

        machineIo.InFlight.RemoveRange(index, machineIo.InFlight.Count - index);
        machineIo.DiscardUnsentCommands();
        RecountSchedules(machineIo, now);

        string reason = $"'{lateBoard.Communicator.Name}' {(lateBoard.IsLost ? "was lost and " : "")}didn't receive a command " +
            $"{Constants.RECOVERY_DEADLINE_SECONDS * 1000:0} ms before it was due";
        LatchFault(machineIo, FaultType.CommunicationFailed, reason);
        logger.Log(Helper.GetFormattedDisplayMessage(first.QueuedCommand.Command, ErrorLevel.Error, reason));
        machineIo.PublishEvent(new CommandFailedEvent(first.QueuedCommand, reason));

        MachineStatePredicted lastKept = machineIo.InFlight.Count > 0
            ? machineIo.InFlight[^1].QueuedCommand.ResultantMachine!
            : machineIo.Machine.CurrentState;
        planner?.Post(new ResetToMessage(machineIo.Id, lastKept, machineIo.Generation, null, machineIo.LastAcceptedBatchId));

        // Sending keeps running so the commands before it resolve and are watched by the watchdog.
        SetStatus(machineIo, MachineQueueStatus.Stopped, machineIo.SendStatus);
        logger.Log("Machine stopped. Every board finishes the commands before this one; it and everything after it were " +
            "cancelled. Clear faults once they have finished and every board is connected.");
    }

    /// <summary>
    /// Works out each board's schedule again from the commands still in flight, after some were cancelled: when its
    /// last command ends, how many conditional commands it still waits for, and when the latest command starts.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="now">Host time, in seconds.</param>
    private static void RecountSchedules(MachineIo machineIo, double now)
    {
        foreach (BoardIo boardIo in machineIo.Boards.Values)
        {
            List<InFlightCommand> kept = [.. machineIo.InFlight.Where(command => SendsTo(command, boardIo))];
            boardIo.UnresolvedConditionalCount = kept.Count(command => command.QueuedCommand.Command is IConditionalCommand);
            if (boardIo.UnresolvedConditionalCount == 0)
                boardIo.SecondsQueuedAfterConditional = 0;
            if (kept.All(command => !double.IsNaN(command.StartsAt)))
                boardIo.ScheduledEndHostSeconds = kept
                    .Select(command => command.StartsAt + Math.Max(0, command.QueuedCommand.ExpectedDuration.Seconds))
                    .DefaultIfEmpty(now)
                    .Max();
        }

        machineIo.LastScheduledStart = machineIo.InFlight
            .Select(command => command.StartsAt)
            .Where(startsAt => !double.IsNaN(startsAt))
            .DefaultIfEmpty(double.NegativeInfinity)
            .Max();
    }

    /// <summary>
    /// True if a command has a message for a board.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="boardIo">The board.</param>
    /// <returns>True if the command is sent to the board.</returns>
    private static bool SendsTo(InFlightCommand command, BoardIo boardIo) =>
        command.QueuedCommand.Messages.Any(message => message.CommunicatorId == boardIo.Communicator.Id);

    /// <summary>
    /// Latches a fault in the machine's <see cref="Machine.Faults"/> and raises a <see cref="FaultDetectedEvent"/>.
    /// The caller is responsible for stopping the machine.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="faultType">The kind of fault.</param>
    /// <param name="message">What happened, for the user.</param>
    private static void LatchFault(MachineIo machineIo, FaultType faultType, string message)
    {
        LatchedFault fault = new(faultType, message, HostClock.NowSeconds);
        bool latched = machineIo.Machine.Faults.Latch(fault);
        machineIo.PublishEvent(new FaultDetectedEvent(fault, AlreadyLatched: !latched));
    }

    /// <summary>
    /// Sends an immediate message without fields to every board through its link, right away. Failures are ignored: a
    /// board that doesn't answer is found lost by its link.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="commandCode">Immediate message to send.</param>
    private static void SendToAllBoards(MachineIo machineIo, CommandCode commandCode)
    {
        byte[] message = EncodeWithoutFields(commandCode);
        foreach (BoardIo boardIo in machineIo.Boards.Values)
            SendImmediateNow(boardIo, message);
    }

    /// <summary>
    /// Queues an immediate message on a board's link and, unless the board is lost, transmits it at once.
    /// </summary>
    /// <param name="boardIo">The board.</param>
    /// <param name="message">The encoded message.</param>
    /// <returns>False if the board can't take it (see <see cref="BoardIo.SendImmediate"/>).</returns>
    private static bool SendImmediateNow(BoardIo boardIo, ReadOnlySpan<byte> message)
    {
        if (!boardIo.SendImmediate(message))
            return false;
        if (!boardIo.IsLost)
            boardIo.Transmit(HostClock.NowSeconds);
        return true;
    }

    /// <summary>
    /// Encodes a message that has no fields, such as <see cref="CommandCode.PAUSE"/>.
    /// </summary>
    /// <param name="commandCode">The message.</param>
    /// <returns>The encoded message.</returns>
    /// <exception cref="InvalidOperationException"><c>protocol.def</c> has no such message without fields.</exception>
    private static byte[] EncodeWithoutFields(CommandCode commandCode)
    {
        Result<byte[]> message = CommunicationSchema.Encode(commandCode.ToString());
        return message.IsSuccess
            ? message.Value
            : throw new InvalidOperationException($"{commandCode} can't be encoded without fields: {message.Exception.Message}");
    }

    /// <summary>
    /// Encodes a message without fields for one board.
    /// </summary>
    /// <param name="communicatorId">The board's communicator.</param>
    /// <param name="commandCode">The message.</param>
    /// <returns>The message.</returns>
    /// <exception cref="InvalidOperationException"><c>protocol.def</c> has no such message without fields.</exception>
    private static BoardMessage EncodeForBoard(uint communicatorId, CommandCode commandCode)
    {
        Result<BoardMessage> message = BoardMessage.Encode(communicatorId, commandCode.ToString());
        return message.IsSuccess
            ? message.Value
            : throw new InvalidOperationException($"{commandCode} can't be encoded without fields: {message.Exception.Message}");
    }

    /// <summary>
    /// Sets the machine's planning and sending statuses, publishes them for other threads, and raises a
    /// <see cref="StatusChangedEvent"/> if the shown status changed. Waiting
    /// <see cref="EpsilonEngine.WhenAllCommandsComplete"/> calls fail if the machine stops running.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="enqueueStatus">New planning status.</param>
    /// <param name="sendStatus">New sending status.</param>
    private static void SetStatus(MachineIo machineIo, MachineQueueStatus enqueueStatus, MachineQueueStatus sendStatus)
    {
        MachineQueueStatus before = machineIo.GetStatus();
        machineIo.EnqueueStatus = enqueueStatus;
        machineIo.SendStatus = sendStatus;
        machineIo.PublishStatus();
        MachineQueueStatus after = machineIo.GetStatus();

        if (after != MachineQueueStatus.Running)
        {
            foreach (TaskCompletionSource<Result> completion in machineIo.CompletionWaiters)
                completion.TrySetResult(new InvalidOperationException($"Not every command completed: the machine is {after}."));
            machineIo.CompletionWaiters.Clear();
        }

        if (before != after)
            machineIo.PublishEvent(new StatusChangedEvent(after));
    }

    /// <summary>
    /// Once a conditional command finishes, its boards' end times are known again: the command's completion time
    /// plus whatever was sent after it.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="inFlightCommand">The conditional command that resolved.</param>
    private static void UpdateScheduleAfterConditional(MachineIo machineIo, InFlightCommand inFlightCommand)
    {
        double now = HostClock.NowSeconds;
        foreach ((uint communicatorId, CommandOutcome outcome) in inFlightCommand.Outcomes)
        {
            if (!machineIo.Boards.TryGetValue(communicatorId, out BoardIo? state))
                continue;

            state.UnresolvedConditionalCount = Math.Max(0, state.UnresolvedConditionalCount - 1);
            if (state.UnresolvedConditionalCount > 0)
                continue;

            double completedAt = outcome.CompletionTick > 0 && state.ClockSync.IsSynced
                ? Math.Min(now, state.ClockSync.BoardTicksToHost(outcome.CompletionTick))
                : now;
            state.ScheduledEndHostSeconds = completedAt + state.SecondsQueuedAfterConditional;
            state.SecondsQueuedAfterConditional = 0;
        }
    }

    /// <summary>
    /// Handles a board's <see cref="CommandCode.PIN_CHANGED"/>: records the state of the machine's
    /// <see cref="DigitalInput"/> on that pin and raises a <see cref="DigitalInputChangedEvent"/>.
    /// </summary>
    /// <param name="machineIo">The board's machine.</param>
    /// <param name="boardIo">The board.</param>
    /// <param name="message">The decoded message.</param>
    /// <param name="receivedAt">Host time the frame arrived.</param>
    /// <param name="source">The board's name, for the log.</param>
    private static void ProcessPinChanged(MachineIo machineIo, BoardIo boardIo, DecodedMessage message, double receivedAt,
        string source)
    {
        byte boardPinId = (byte)message["pin"].Bits;
        MachineStatePredicted state = machineIo.Machine.CurrentState;
        DigitalInput? input = state.Entities.IoDevices.Values
            .Select(device => device.Value as DigitalInput)
            .FirstOrDefault(input => input is not null && input.Pin.BoardsPinId == boardPinId &&
                state.Entities.Boards.TryGetValue(input.Pin.BoardId, out Board? board) && board.CommunicatorId == boardIo.Communicator.Id);
        if (input is null)
        {
            // A watch from before the machine was rebuilt, for example.
            state.ResultMessageLogger.Log($"{source} reported board pin {boardPinId}, which isn't one of the machine's digital inputs.");
            return;
        }

        bool high = message["high"].Bits != 0;
        bool active = high != input.Inverted;
        double settledAt = boardIo.ClockSync.IsSynced ? boardIo.ClockSync.BoardTicksToHost(message["tick"].Bits) : receivedAt;
        machineIo.Machine.Measured.SetDigitalInput(input.Key, active);
        machineIo.PublishEvent(new DigitalInputChangedEvent(input.Key, active, high, settledAt));
    }

    /// <summary>
    /// Records the values that sent or resolved messages set outputs to, in <see cref="MachineStateMeasured.OutputValues"/>,
    /// and raises an <see cref="OutputSetEvent"/> for each. Messages of other kinds, and pins that aren't one of the
    /// machine's output devices, are skipped.
    /// </summary>
    /// <param name="machineIo">The machine, with the state the messages were sent or resolved in as its current state.</param>
    /// <param name="messages">The messages.</param>
    /// <param name="code">The kind that sets an output: <see cref="CommandCode.SET_PIN_OUTPUT"/> for an immediate
    /// command, <see cref="CommandCode.QUEUED_SET_PIN_OUTPUT"/> for a queued one.</param>
    private static void RecordOutputs(MachineIo machineIo, IEnumerable<BoardMessage> messages, CommandCode code)
    {
        string name = code.ToString();
        foreach (BoardMessage message in messages)
        {
            if (message.Definition.Name != name)
                continue;
            Result<DecodedMessage> decoded = CommunicationSchema.Decode(message.Bytes.AsSpan());
            if (decoded.IsError)
                continue;

            byte boardPinId = (byte)decoded.Value!["pin"].Bits;
            double pinValue = decoded.Value.Number("value");
            IoDevice? found = FindBoardIoDevice(machineIo.Machine.CurrentState, message.CommunicatorId, boardPinId,
                device => device.IsOutput);
            if (!found.HasValue)
                continue;
            IoDevice output = found.Value;

            double value = output.IsInverted ? 1 - pinValue : pinValue;
            machineIo.Machine.Measured.SetOutputValue(output.Key, value);
            machineIo.PublishEvent(new OutputSetEvent(output.Key, value));
        }
    }

    /// <summary>
    /// Finds the I/O device on a board's pin.
    /// </summary>
    /// <param name="state">The machine's state.</param>
    /// <param name="communicatorId">Id of the board's communicator.</param>
    /// <param name="boardPinId">The board's id for the pin.</param>
    /// <param name="match">Which devices count, such as outputs only.</param>
    /// <returns>The first matching device on that pin, or null if there is none.</returns>
    private static IoDevice? FindBoardIoDevice(MachineStatePredicted state, uint communicatorId, byte boardPinId,
        Func<IoDevice, bool> match)
    {
        foreach (IoDevice device in state.Entities.IoDevices.Values)
            if (match(device) && device.Pin.BoardsPinId == boardPinId &&
                state.Entities.Boards.TryGetValue(device.Pin.BoardId, out Board? board) && board.CommunicatorId == communicatorId)
                return device;
        return null;
    }

    /// <summary>
    /// Forgets the recorded input states and output values of every I/O device on a board, because it was reset or
    /// restarted: it no longer watches its inputs, and may no longer hold its outputs.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="communicatorId">Id of the board's communicator.</param>
    private static void ForgetBoardIoDevices(MachineIo machineIo, uint communicatorId)
    {
        MachineStatePredicted state = machineIo.Machine.CurrentState;
        List<IoDeviceKey> devices = [.. state.Entities.IoDevices.Values
            .Where(device => state.Entities.Boards.TryGetValue(device.Pin.BoardId, out Board? board) && board.CommunicatorId == communicatorId)
            .Select(device => device.Key)];
        machineIo.Machine.Measured.ForgetIoDevices(devices);
    }

    /// <summary>
    /// Handles a board's <see cref="CommandCode.TEMPERATURES"/>: records each thermometer's temperature and each heater's
    /// power in <see cref="Machine.Measured"/> and raises a <see cref="TemperaturesMeasuredEvent"/>. Thermistors without
    /// a reading yet, and thermometers or controllers the machine doesn't have (from before it was rebuilt), are left out.
    /// </summary>
    /// <param name="machineIo">The board's machine.</param>
    /// <param name="boardIo">The board.</param>
    /// <param name="message">The decoded message.</param>
    private static void ProcessTemperatures(MachineIo machineIo, BoardIo boardIo, DecodedMessage message)
    {
        MachineStatePredicted state = machineIo.Machine.CurrentState;
        uint communicatorId = boardIo.Communicator.Id;
        bool OnThisBoard(uint boardId) =>
            state.Entities.Boards.TryGetValue(boardId, out Board? board) && board.CommunicatorId == communicatorId;

        ImmutableDictionary<uint, Temperature>.Builder temperatures = ImmutableDictionary.CreateBuilder<uint, Temperature>();
        foreach (ImmutableArray<RawValue> entry in message.Entries("thermometers"))
        {
            byte boardPinId = (byte)entry[0].Bits;
            ulong millikelvin = entry[1].Bits;
            if (millikelvin == 0)
                continue;
            foreach ((uint thermometerId, Thermometer thermometer) in state.Entities.Thermometers)
            {
                if (thermometer.Pin.BoardsPinId != boardPinId || !OnThisBoard(thermometer.Pin.BoardId))
                    continue;
                Temperature temperature = Temperature.FromKelvins(millikelvin / 1000.0);
                machineIo.Machine.Measured.SetTemp(thermometerId, temperature);
                temperatures[thermometerId] = temperature;
            }
        }

        ImmutableDictionary<uint, double>.Builder powers = ImmutableDictionary.CreateBuilder<uint, double>();
        foreach (ImmutableArray<RawValue> entry in message.Entries("heaters"))
        {
            uint controllerId = (uint)entry[0].Bits;
            if (!state.Entities.TempControllers.TryGetValue(controllerId, out TempController? controller) || !OnThisBoard(controller.BoardId))
                continue;
            double power = entry[1].Bits / 255.0;
            machineIo.Machine.Measured.SetHeaterPower(controllerId, power);
            powers[controllerId] = power;
        }

        machineIo.PublishEvent(new TemperaturesMeasuredEvent(communicatorId, temperatures.ToImmutable(), powers.ToImmutable()));
    }

    /// <summary>
    /// Handles a board's <see cref="CommandCode.FAULT_REPORT"/>: marks the board's heaters off (it turned them off),
    /// latches the fault type it maps to and, if the machine is still running, pausing or paused, stops it. The <see cref="BoardRunState.Faulted"/> status that follows then
    /// finds the machine already stopped.
    /// </summary>
    /// <param name="machineIo">The board's machine.</param>
    /// <param name="boardIo">The board that faulted.</param>
    /// <param name="report">The report.</param>
    /// <param name="source">The board's name, for the log.</param>
    private void ProcessFaultReport(MachineIo machineIo, BoardIo boardIo, FaultReport report, string source)
    {
        string message = report.Describe(source);
        // A faulting board turns its heaters off, so they are off in the state the planner starts from again.
        HashSet<uint> boardIds = machineIo.Machine.CurrentState.Entities.Boards
            .Where(pair => pair.Value.CommunicatorId == boardIo.Communicator.Id)
            .Select(pair => pair.Key).ToHashSet();
        machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithHeatersOff(boardIds);
        if (machineIo.SendStatus is MachineQueueStatus.Running or MachineQueueStatus.Pausing or MachineQueueStatus.Paused)
            Fault(machineIo, null, report.Type, message);
        else
        {
            // Already stopped: latch it too, so the user sees every reason.
            LatchFault(machineIo, report.Type, message);
            machineIo.Machine.CurrentState.ResultMessageLogger.Log($"Error: {message}.");
        }
    }

    /// <summary>
    /// Handles a <see cref="CommandCode.STATUS_REPORT"/>: finishes a pause once every board has paused,
    /// and stops the machine if a board reports it stopped on its own.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board the message came from.</param>
    /// <param name="status">The reported status.</param>
    /// <param name="source">Description of the sender, for the log.</param>
    private void ProcessBoardStatus(MachineIo machineIo, BoardIo boardIo, BoardStatus status, string source)
    {
        machineIo.Machine.Measured.SetBoardStatus(status);
        boardIo.LastFinishedReported = status.LastCompletedCommandNumber;

        machineIo.PublishEvent(new BoardStatusEvent(status));

        // After a fault, the axes move to where the steppers stopped once every board is at rest.
        if (!status.Moving && machineIo.BoardsYetToStop.Remove(status.CommunicatorId) && machineIo.BoardsYetToStop.Count <= 0)
            FinishStop(machineIo);

        switch (status.State)
        {
            // A pause finishes once every board's steppers are at rest, after their stop tails.
            case BoardRunState.Paused when machineIo.SendStatus == MachineQueueStatus.Pausing && !status.Moving:
                machineIo.BoardsYetToPause.Remove(status.CommunicatorId);
                if (machineIo.BoardsYetToPause.Count <= 0)
                    FinishPause(machineIo);
                break;

            // The board stopped on its own, for example from a hardware emergency stop button.
            case BoardRunState.EmergencyStopped when machineIo.SendStatus != MachineQueueStatus.EmergencyStopped:
                SendToAllBoards(machineIo, CommandCode.EMERGENCY_STOP);
                ApplyEmergencyStop(machineIo, $"{source} reported an emergency stop");
                break;

            case BoardRunState.Faulted when machineIo.SendStatus is MachineQueueStatus.Running or MachineQueueStatus.Pausing:
                Fault(machineIo, null, FaultType.BoardFault, $"{source} reported a fault");
                break;
        }
    }

    /// <summary>
    /// Called once every board has confirmed it paused with its steppers at rest. The boards discarded every command
    /// they hadn't finished, and stopped the running ones where they were, so the axes are moved to where the steppers
    /// stopped (<see cref="CorrectPositions"/>) and the unfinished commands (and everything not sent yet) are planned
    /// again from there, in order, when the machine resumes. Moves go to absolute targets, so one that was cut short
    /// finishes its way from where it stopped.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void FinishPause(MachineIo machineIo)
    {
        List<ICommand> commandsToRunAgain = [];
        foreach (InFlightCommand inFlightCommand in machineIo.InFlight)
            commandsToRunAgain.Add(inFlightCommand.QueuedCommand.Command);

        foreach (QueuedCommand queuedCommand in machineIo.ReadyToSend)
            if (!machineIo.InFlight.Any(inFlight => ReferenceEquals(inFlight.QueuedCommand, queuedCommand)))
                commandsToRunAgain.Add(queuedCommand.Command);

        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;

        if (!CorrectPositions(machineIo))
        {
            DiscardEverything(machineIo);
            SetStatus(machineIo, MachineQueueStatus.Stopped, MachineQueueStatus.Stopped);
            logger.Log("Error: the pause couldn't work out where the axes stopped. Queued commands were discarded and " +
                "all axes must be homed again. Clear faults to continue.");
            return;
        }

        machineIo.DiscardUnresolvedCommands(HostClock.NowSeconds);
        planner?.Post(new ResetToMessage(
            machineIo.Id, machineIo.Machine.CurrentState, machineIo.Generation, commandsToRunAgain, machineIo.LastAcceptedBatchId));

        SetStatus(machineIo, MachineQueueStatus.Paused, MachineQueueStatus.Paused);
        logger.Log("Paused. Unfinished commands will run when resumed.");
    }

    /// <summary>
    /// Host side of an emergency stop: everything unresolved is discarded and, since the boards stopped mid-command,
    /// no axis position can be trusted.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="reason">Why the emergency stop happened, for the log.</param>
    private void ApplyEmergencyStop(MachineIo machineIo, string reason)
    {
        LatchFault(machineIo, FaultType.EmergencyStop, reason);
        // The boards turned their heaters off too, so a program sent again heats them again rather than skipping its
        // targets as already set.
        machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithAllAxesUnhomed().WithHeatersOff();
        DiscardEverything(machineIo);
        machineIo.Machine.LiveAdjustments.Clear();
        SetStatus(machineIo, MachineQueueStatus.EmergencyStopped, MachineQueueStatus.EmergencyStopped);
        machineIo.Machine.CurrentState.ResultMessageLogger.Log(
            $"{reason}. All queued commands were discarded and all axes must be homed again. Clear faults to continue.");
    }

    /// <summary>
    /// Periodically sends <see cref="CommandCode.CLOCK_SYNC_REQUEST"/> to every connected board whose <see cref="Board"/>
    /// has been added to the machine, and finds boards that have gone silent.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void MaintainClockSync(MachineIo machineIo)
    {
        double now = HostClock.NowSeconds;
        foreach (BoardIo boardIo in machineIo.Boards.Values.ToList())
        {
            // Lost boards are polled by TransmitToBoards.
            if (boardIo.IsLost)
                continue;

            ClockSync clockSync = boardIo.ClockSync;
            if (boardIo.HeartbeatArmed && now - boardIo.LastHeardAt > Constants.BOARD_LOST_AFTER_SECONDS)
            {
                BoardLost(machineIo, boardIo, $"nothing received for {now - boardIo.LastHeardAt:0.#} s");
                continue;
            }

            if (clockSync.RequestSentAt is double sentAt)
            {
                if (now - sentAt < CLOCK_SYNC_RESPONSE_TIMEOUT_SECONDS)
                    continue;
                clockSync.RequestSentAt = null;
            }

            if (now - clockSync.LastRequestAt < GetClockSyncInterval(clockSync) || !boardIo.HasSession)
                continue;

            if (boardIo.Identity is not BoardIdentity identity)
                continue;

            clockSync.NominalFrequencyHz = identity.ClockFrequency.Hertz;
            clockSync.LastRequestAt = now;
            if (!boardIo.SendImmediate(EncodeWithoutFields(CommandCode.CLOCK_SYNC_REQUEST)))
                continue;

            // Transmitted at once so the request leaves when it is timed.
            double sendTime = HostClock.NowSeconds;
            clockSync.RequestSentAt = sendTime;
            if (!boardIo.Transmit(sendTime))
                BoardLost(machineIo, boardIo, "a clock sync request couldn't be sent");
        }
    }

    /// <summary>
    /// Sends what each board's link has due, finds boards whose link got no reply, and polls lost boards every
    /// <see cref="Constants.LOST_BOARD_POLL_SECONDS"/>.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void TransmitToBoards(MachineIo machineIo)
    {
        double now = HostClock.NowSeconds;
        foreach (BoardIo boardIo in machineIo.Boards.Values.ToList())
        {
            if (boardIo.IsLost)
            {
                if (now - boardIo.LastPolledAt < Constants.LOST_BOARD_POLL_SECONDS)
                    continue;
                boardIo.LastPolledAt = now;

                // The link only resends while a frame is unacked, and any reply brings the board back.
                if (boardIo.Unacked == 0 && boardIo.HasSession)
                    boardIo.SendImmediate(EncodeWithoutFields(CommandCode.CLOCK_SYNC_REQUEST));
                boardIo.Transmit(now);
                continue;
            }

            if (boardIo.HeartbeatArmed && boardIo.ResendsWithoutReply >= Constants.LINK_MAX_RESENDS_WITHOUT_REPLY)
                BoardLost(machineIo, boardIo, $"no reply after {boardIo.ResendsWithoutReply} resends");
            else if (!boardIo.Transmit(now))
                BoardLost(machineIo, boardIo, "sending to it failed");
        }
    }

    /// <summary>
    /// Faults the machine if a board stops responding: if the front in-flight command takes much longer than
    /// expected, or if a pause isn't confirmed.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void CheckWatchdogs(MachineIo machineIo)
    {
        double now = HostClock.NowSeconds;

        if (machineIo.SendStatus == MachineQueueStatus.Pausing &&
            now - machineIo.PauseRequestedAt > PAUSE_CONFIRMATION_TIMEOUT_SECONDS)
        {
            IEnumerable<string> boardNames = machineIo.BoardsYetToPause
                .Select(id => machineIo.Communicators.TryGetValue(id, out ICommunicator? communicator) ? $"'{communicator.Name}'" : $"communicator {id}");
            Fault(machineIo, null, FaultType.WatchdogTimeout, $"{string.Join(", ", boardNames)} didn't confirm the pause within {PAUSE_CONFIRMATION_TIMEOUT_SECONDS} s, so it's unknown which commands ran");
            return;
        }

        if (machineIo.SendStatus != MachineQueueStatus.Running || machineIo.InFlight.Count <= 0)
        {
            machineIo.WatchdogFront = (null, now);
            return;
        }

        InFlightCommand front = machineIo.InFlight[0];

        // Start timing once the command is at the front and fully sent, which is when the board can start it.
        if (!ReferenceEquals(machineIo.WatchdogFront.Command, front) || !front.AllMessagesSent)
        {
            machineIo.WatchdogFront = (front, now);
            return;
        }

        double allowedSeconds = GetAllowedSeconds(front);
        if (now - machineIo.WatchdogFront.Since > allowedSeconds)
            Fault(machineIo, front.QueuedCommand, FaultType.WatchdogTimeout, $"no response from the board within {allowedSeconds:0.#} s");
    }

    /// <summary>
    /// Hands the messages of the commands in <see cref="MachineIo.ReadyToSend"/> to their boards' links and tracks the
    /// commands in <see cref="MachineIo.InFlight"/>. Stops when a board's command buffer or link window has no room for
    /// the next message; the board's <see cref="CommandCode.PROGRESS"/> and acks wake the I/O thread to
    /// continue. Once queued on a link a message is sure to arrive, unless the board is lost.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void SendSomeQueuedCommands(MachineIo machineIo)
    {
        while (machineIo.SendStatus == MachineQueueStatus.Running &&
            machineIo.ReadyToSend.Count > 0)
        {
            QueuedCommand nextCommand = machineIo.ReadyToSend.Peek();

            Debug.Assert(nextCommand.ErrorLevel == ErrorLevel.Warning ||
                nextCommand.ErrorLevel == ErrorLevel.Success,
                $"{nameof(MachineIo)}.{nameof(MachineIo.ReadyToSend)} should only contain {nameof(QueuedCommand)}s with a status of either {ErrorLevel.Warning.ToDisplayStr()} or {ErrorLevel.Success.ToDisplayStr()}.");

            Debug.Assert(nextCommand.ResultantMachine is not null,
                $"{nameof(MachineIo)}.{nameof(MachineIo.ReadyToSend)} should never contain a null {nameof(QueuedCommand)}.{nameof(QueuedCommand.ResultantMachine)}.");

            // Commands with no messages don't need a board.
            if (nextCommand.Messages.Count <= 0)
            {
                machineIo.ReadyToSend.Dequeue();

                if (machineIo.InFlight.Count <= 0)
                {
                    // Just apply the resultant machine if there are no commands in front of the current one.
                    machineIo.CountResolved(nextCommand);
                    ToolKey? oldTool = machineIo.Machine.CurrentState.ActiveToolId;
                    IImmutableSet<EntityKey> oldInactive = machineIo.Machine.CurrentState.InactiveEntities;
                    machineIo.Machine.CurrentState = nextCommand.ResultantMachine;
                    if (nextCommand.Command is not TrajectorySlice)
                        machineIo.PublishEvent(new CommandResolvedEvent(nextCommand));
                    PublishActiveToolChange(machineIo, oldTool);
                    ApplyActivityChange(machineIo, nextCommand, oldInactive);

                    // Everything before a script call (or a pause) has run: the planner starts the script, or carries on
                    // planning behind the pause.
                    if (nextCommand.Command is RunScriptCommand or PauseQueueableCommand)
                        planner?.Post(new BarrierResolvedMessage(machineIo.Id, nextCommand, nextCommand.ResultantMachine, machineIo.Generation));
                    if (nextCommand.Command is IQueuedImmediateCommand queuedImmediate)
                        SendWhenReached(machineIo, queuedImmediate);
                }
                else
                {
                    // We can't apply the resultant machine until the earlier sent commands are completed.
                    machineIo.InFlight.Add(new InFlightCommand(nextCommand) { AllMessagesSent = true });
                }

                continue;
            }

            if (machineIo.CommandBeingSent is null && !ReadyToReattach(machineIo, nextCommand))
                return;
            if (machineIo.CommandBeingSent is null && !StartSendingCommand(machineIo, nextCommand))
                return;

            InFlightCommand commandBeingSent = machineIo.CommandBeingSent!;

            while (machineIo.MessagesReadyToSend.Count > 0)
            {
                (uint communicatorId, CommandTiming timing, byte[] message) = machineIo.MessagesReadyToSend.Peek();
                BoardIo boardIo = machineIo.Boards[communicatorId];

                // No room in the board's buffer or the link's window: try again once it frees some.
                if (!boardIo.CanSendQueued(timing, message))
                    return;

                ulong number = boardIo.SendQueued(timing, message);
                boardIo.InFlightByNumber[number] = commandBeingSent;
                commandBeingSent.PendingMessages.Add((communicatorId, number));
                machineIo.MessagesReadyToSend.Dequeue();
            }

            // Every message of the command has been sent.
            commandBeingSent.AllMessagesSent = true;
            machineIo.ReadyToSend.Dequeue();
            machineIo.CommandBeingSent = null;
            if (nextCommand.Command is not TrajectorySlice)
                machineIo.PublishEvent(new CommandSentEvent(nextCommand));

            // Resolve in case the board already reported every message complete.
            ResolveCompletedCommands(machineIo);
        }
    }

    /// <summary>
    /// Reattaches the boards a <see cref="SetEntitiesActiveCommand"/> reactivates before it is sent, one at a time:
    /// makes each one's communicator from its definition on a pool thread, retrying every
    /// <see cref="REATTACH_RETRY_SECONDS"/>, then waits for it to identify itself as the same board
    /// (<see cref="CheckReattachedBoard"/>). Fails with <see cref="FaultType.ReattachFailed"/> once the command's timeout
    /// has passed.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="nextCommand">The front command of <see cref="MachineIo.ReadyToSend"/>.</param>
    /// <returns>True if it can be sent (it reattaches nothing, or every board is back), false while it waits.</returns>
    private bool ReadyToReattach(MachineIo machineIo, QueuedCommand nextCommand)
    {
        IImmutableSet<uint> reattached = SetEntitiesActiveCommand.ReattachedCommunicators(nextCommand);
        Reattachment? reattaching = machineIo.Reattaching;
        if (reattaching is not null && !ReferenceEquals(reattaching.Command, nextCommand))
            machineIo.Reattaching = reattaching = null;
        if (reattached.Count <= 0)
            return true;

        double now = HostClock.NowSeconds;
        if (reattaching is null)
        {
            uint[] waiting = [.. reattached.Order().Where(id => !machineIo.Boards.ContainsKey(id))];
            if (waiting.Length <= 0)
                return true;
            SetEntitiesActiveCommand command = (SetEntitiesActiveCommand)nextCommand.Command;
            machineIo.Reattaching = reattaching = new Reattachment(nextCommand, waiting[0], now + command.Timeout.Seconds);
            machineIo.Machine.CurrentState.ResultMessageLogger.Log(
                $"Reattaching '{ReattachedBoardName(reattaching)}' (waiting up to {command.Timeout.Seconds:0.#} s).");
        }

        if (now > reattaching.Deadline)
        {
            string timeout = $"{((SetEntitiesActiveCommand)nextCommand.Command).Timeout.Seconds:0.#} s";
            FailReattach(machineIo, reattaching, reattaching.Attached
                ? $"it was found but didn't identify itself within {timeout}"
                : $"it wasn't found within {timeout}{(reattaching.LastError is string error ? $" ({error})" : "")}");
            return false;
        }
        if (!reattaching.Attached && !reattaching.Attempting && now >= reattaching.NextAttemptAt)
            StartReattachAttempt(machineIo, reattaching);
        return false;
    }

    /// <summary>
    /// The name of the board being reattached, for messages.
    /// </summary>
    /// <param name="reattaching">The reattachment.</param>
    /// <returns>The board's name, or its communicator id.</returns>
    private static string ReattachedBoardName(Reattachment reattaching) =>
        reattaching.Command.InitialMachine?.Entities.Boards.Values
            .FirstOrDefault(board => board.CommunicatorId == reattaching.CommunicatorId)?.Name
        ?? $"communicator {reattaching.CommunicatorId}";

    /// <summary>
    /// Makes and opens a reattached board's communicator from its definition on a pool thread (finding a USB device and
    /// opening a port can take a while), subscribed before it opens, and posts a <see cref="ReattachAttemptedMessage"/>.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="reattaching">The reattachment.</param>
    private void StartReattachAttempt(MachineIo machineIo, Reattachment reattaching)
    {
        uint machineId = machineIo.Id;
        uint communicatorId = reattaching.CommunicatorId;
        if (reattaching.Command.InitialMachine?.Entities.Communicators.TryGetValue(communicatorId, out CommunicatorDefinition definition) != true)
        {
            FailReattach(machineIo, reattaching, "it has no communicator definition");
            return;
        }
        reattaching.Attempting = true;
        Task.Run(() =>
        {
            Result<ICommunicator> result;
            try
            {
                Result<ICommunicator> created = definition.CreateCommunicator();
                if (created.IsError)
                    result = created;
                else
                {
                    ICommunicator communicator = created.Value!;
                    communicator.Id = communicatorId;
                    communicator.MachineId = machineId;
                    Subscribe(machineIo, communicator);
                    if (communicator.Connect())
                        result = communicator;
                    else
                    {
                        Unsubscribe(machineIo, communicator);
                        result = new IOException($"'{communicator.Name}' couldn't be opened");
                    }
                }
            }
            catch (Exception ex)
            {
                result = ex;
            }
            Post(new ReattachAttemptedMessage(machineId, communicatorId, result));
        });
    }

    /// <summary>
    /// Handles the end of an attempt to open a reattached board's communicator: a failure is retried after
    /// <see cref="REATTACH_RETRY_SECONDS"/>; an open communicator puts the board back in <see cref="MachineIo.Boards"/>
    /// with a new link, <c>RESET</c> and <c>IDENTIFY</c>, as at first contact. One that is no longer wanted (the
    /// reattachment failed or was discarded meanwhile) is closed.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="attempted">The attempt's result.</param>
    private void FinishReattachAttempt(MachineIo machineIo, ReattachAttemptedMessage attempted)
    {
        Reattachment? reattaching = machineIo.Reattaching;
        if (reattaching is null || reattaching.CommunicatorId != attempted.CommunicatorId || reattaching.Attached)
        {
            if (attempted.Communicator.IsSuccess)
            {
                Unsubscribe(machineIo, attempted.Communicator.Value!);
                attempted.Communicator.Value!.Disconnect();
            }
            return;
        }

        reattaching.Attempting = false;
        if (attempted.Communicator.IsError)
        {
            reattaching.LastError = attempted.Communicator.Exception.Message;
            reattaching.NextAttemptAt = HostClock.NowSeconds + REATTACH_RETRY_SECONDS;
            return;
        }

        ICommunicator communicator = attempted.Communicator.Value!;
        lock (machineIo.Communicators)
            machineIo.Communicators[communicator.Id] = communicator;
        machineIo.DetachedBoards.Remove(communicator.Id);
        machineIo.DetachedIdentities.TryRemove(communicator.Id, out _);
        BoardIo boardIo = new(communicator, HostClock.NowSeconds);
        machineIo.Boards[communicator.Id] = boardIo;
        boardIo.SendImmediate(EncodeWithoutFields(CommandCode.RESET));
        ForgetBoardIoDevices(machineIo, communicator.Id);
        RequestIdentity(boardIo);
        reattaching.Attached = true;
    }

    /// <summary>
    /// Checks that a reattached board is the one that was detached, by its unique id: a different board fails the
    /// reattachment (a tool changer that picked up the wrong tool). The same board lets the command be sent, which
    /// sends its setup again.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="reattaching">The reattachment.</param>
    /// <param name="identity">The identity the board reported.</param>
    private void CheckReattachedBoard(MachineIo machineIo, Reattachment reattaching, BoardIdentity identity)
    {
        Board? expected = reattaching.Command.InitialMachine?.Entities.Boards.Values
            .FirstOrDefault(board => board.CommunicatorId == reattaching.CommunicatorId);
        if (expected is not null && !expected.Identity.UniqueId.AsSpan().SequenceEqual(identity.UniqueId.AsSpan()))
        {
            FailReattach(machineIo, reattaching,
                $"a different board answered (unique id {Convert.ToHexString(identity.UniqueId.AsSpan())}, not {Convert.ToHexString(expected.Identity.UniqueId.AsSpan())})");
            return;
        }
        machineIo.Reattaching = null;
        machineIo.Machine.CurrentState.ResultMessageLogger.Log($"Reattached '{ReattachedBoardName(reattaching)}'; setting it up again.");
    }

    /// <summary>
    /// Fails a reattachment: the board is detached again and the machine stops with
    /// <see cref="FaultType.ReattachFailed"/>, discarding the command and everything after it. The board stays inactive.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="reattaching">The reattachment.</param>
    /// <param name="reason">Why it failed.</param>
    private void FailReattach(MachineIo machineIo, Reattachment reattaching, string reason)
    {
        machineIo.Reattaching = null;
        machineIo.Detach(reattaching.CommunicatorId);
        Fault(machineIo, null, FaultType.ReattachFailed, $"'{ReattachedBoardName(reattaching)}' couldn't be reattached: {reason}");
    }

    /// <summary>
    /// Subscribes the I/O thread to a communicator: each frame it receives is posted as a
    /// <see cref="FrameReceivedMessage"/>. The handler is kept in <see cref="MachineIo.ReceiveHandlers"/>, so detaching
    /// the board can unsubscribe it.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="communicator">The communicator, with its id and machine id set.</param>
    internal void Subscribe(MachineIo machineIo, ICommunicator communicator)
    {
        // The communicator raises BytesReceived on one receive thread at a time, which owns the splitter.
        FrameSplitter splitter = new();
        EventHandler<byte[]> handler = (sender, bytes) =>
            splitter.Push(bytes, frame =>
                Post(new FrameReceivedMessage(communicator, frame.IsSuccess ? frame.Value : null, HostClock.NowSeconds)));
        machineIo.ReceiveHandlers[communicator.Id] = handler;
        communicator.BytesReceived += handler;
    }

    /// <summary>
    /// Undoes <see cref="Subscribe"/>.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="communicator">The communicator.</param>
    private static void Unsubscribe(MachineIo machineIo, ICommunicator communicator)
    {
        if (machineIo.ReceiveHandlers.TryGetValue(communicator.Id, out EventHandler<byte[]>? handler))
        {
            communicator.BytesReceived -= handler;
            machineIo.ReceiveHandlers.TryRemove(new KeyValuePair<uint, EventHandler<byte[]>>(communicator.Id, handler));
        }
    }

    /// <summary>
    /// Starts sending the front command of <see cref="MachineIo.ReadyToSend"/>: decides when each board should start
    /// it and fills <see cref="MachineIo.MessagesReadyToSend"/>. Each board puts the timing prefix in front of its
    /// message as it sends it (<see cref="BoardIo.SendQueued"/>).
    /// Returns false (and stops sending) if the command can't be sent.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="queuedCommand">The front command of <see cref="MachineIo.ReadyToSend"/>.</param>
    /// <returns>True if the command can be sent, false if sending was stopped.</returns>
    private bool StartSendingCommand(MachineIo machineIo, QueuedCommand queuedCommand)
    {
        BoardMessage? missing = queuedCommand.Messages.FirstOrDefault(message => !machineIo.Boards.ContainsKey(message.CommunicatorId));
        if (missing is not null)
        {
            StopBeforeCommand(machineIo, queuedCommand, FaultType.CommandInvalid, $"Communicator {missing.CommunicatorId} doesn't exist");
            return false;
        }

        BoardMessage? mismatched = queuedCommand.Messages.FirstOrDefault(message => machineIo.Boards[message.CommunicatorId].ProtocolMismatch);
        if (mismatched is not null)
        {
            StopBeforeCommand(machineIo, queuedCommand, FaultType.ProtocolMismatch,
                $"'{machineIo.Boards[mismatched.CommunicatorId].Communicator.Name}' doesn't speak this host's protocol");
            return false;
        }

        BoardMessage? tooLong = queuedCommand.Messages.FirstOrDefault(message => message.Bytes.Length > CommandTiming.MAX_QUEUED_MESSAGE_LENGTH);
        if (tooLong is not null)
        {
            StopBeforeCommand(machineIo, queuedCommand, FaultType.CommandInvalid,
                $"The {tooLong.Definition.Name} message is {tooLong.Bytes.Length} bytes, more than the {CommandTiming.MAX_QUEUED_MESSAGE_LENGTH} a queued command can hold");
            return false;
        }

        IReadOnlyDictionary<uint, CommandTiming> timings = ScheduleCommand(machineIo, queuedCommand, out double startsAt);
        // A board's first message starts when scheduled; the rest (a long move's later MOVEs) follow it back to back.
        HashSet<uint> started = [];
        foreach (BoardMessage message in queuedCommand.Messages)
        {
            CommandTiming timing = started.Add(message.CommunicatorId) ? timings[message.CommunicatorId] : CommandTiming.AfterPrevious();
            machineIo.MessagesReadyToSend.Enqueue((message.CommunicatorId, timing, message.Bytes.ToArray()));
        }

        InFlightCommand inFlightCommand = new(queuedCommand) { StartsAt = startsAt };
        machineIo.InFlight.Add(inFlightCommand);
        machineIo.CommandBeingSent = inFlightCommand;
        return true;
    }

    /// <summary>
    /// Decides when each board should start a command.
    /// If every board involved has a synchronized clock and no unresolved conditional command, all of them get the
    /// same start time (as each board's own clock ticks), right after the latest command scheduled on any of the
    /// machine's boards: the machine's commands and <see cref="TrajectorySlice"/>s run one after another, so a slice
    /// that only moves one board still starts when the slice before it (on another board) ends.
    /// Otherwise each board is told to start right after its previous command.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="queuedCommand">The command being scheduled.</param>
    /// <param name="startsAt">Host time the command starts, in seconds, or <see cref="double.NaN"/> if its boards start
    /// it after their previous command.</param>
    /// <returns>The timing for each communicator the command is sent to, keyed by communicator id.</returns>
    private static IReadOnlyDictionary<uint, CommandTiming> ScheduleCommand(MachineIo machineIo, QueuedCommand queuedCommand,
        out double startsAt)
    {
        startsAt = double.NaN;
        double now = HostClock.NowSeconds;
        double durationSeconds = Math.Max(0, queuedCommand.ExpectedDuration.Seconds);
        List<BoardIo> boardIos = [.. queuedCommand.Messages
            .Select(message => message.CommunicatorId)
            .Distinct()
            .Select(id => machineIo.Boards[id])];

        Dictionary<uint, CommandTiming> timings = [];
        bool canUseClock = boardIos.All(state => state.ClockSync.IsSynced && state.UnresolvedConditionalCount <= 0);

        if (canUseClock)
        {
            // Never before an earlier command starts, so cancelling from a command never cancels one that has started.
            double start = Math.Max(Math.Max(now + SCHEDULE_LEAD_SECONDS, machineIo.LastScheduledStart),
                machineIo.Boards.Values.Max(state => state.ScheduledEndHostSeconds));
            machineIo.LastScheduledStart = start;
            startsAt = start;
            foreach (BoardIo state in boardIos)
            {
                timings[state.Communicator.Id] = CommandTiming.AtClock(state.ClockSync.HostToBoardTicks(start));
                state.ScheduledEndHostSeconds = start + durationSeconds;
            }
        }
        else
        {
            foreach (BoardIo state in boardIos)
            {
                timings[state.Communicator.Id] = CommandTiming.AfterPrevious();
                if (state.UnresolvedConditionalCount > 0)
                    state.SecondsQueuedAfterConditional += durationSeconds;
                else
                    state.ScheduledEndHostSeconds = Math.Max(now + SCHEDULE_LEAD_SECONDS, state.ScheduledEndHostSeconds) + durationSeconds;
            }
        }

        // The board's end time is unknown until a conditional command finishes.
        if (queuedCommand.Command is IConditionalCommand)
            foreach (BoardIo state in boardIos)
                state.UnresolvedConditionalCount++;

        return timings;
    }

    /// <summary>
    /// Validates an immediate command against the machine's status, sends its messages and applies its host action.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="command">The immediate command.</param>
    /// <param name="messages">Its messages.</param>
    /// <returns><see cref="Result.Success"/> if it was sent, otherwise the error.</returns>
    private Result SendImmediate(MachineIo machineIo, IImmediateCommand command, IEnumerable<BoardMessage> messages)
    {
        Result result = ValidateHostAction(machineIo, command);
        if (result.IsError)
            return result;

        List<string> failures = SendImmediateMessages(machineIo, messages);
        if (failures.Count > 0)
        {
            result = new Exception($"'{command.Description}' could not be sent to: {string.Join(", ", failures)}.");

            // A pause still applies on the host so nothing more is sent. The boards that didn't receive it
            // never confirm, so the pause times out and stops the machine.
            if (command.HostAction != ImmediateHostAction.Pause)
                return result;
        }

        ApplyHostAction(machineIo, command);
        RecordOutputs(machineIo, messages, CommandCode.SET_PIN_OUTPUT);
        machineIo.Machine.CurrentState.ResultMessageLogger.Log($"Immediate command sent: {command.Description}.");
        return result;
    }

    /// <summary>
    /// Sends immediate messages through their boards' links, at once.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="messages">The messages.</param>
    /// <returns>Names of the boards that couldn't take them (lost, or unknown). Empty if every message was sent.</returns>
    private static List<string> SendImmediateMessages(MachineIo machineIo, IEnumerable<BoardMessage> messages)
    {
        List<string> failures = [];
        foreach (BoardMessage message in messages)
        {
            if (!machineIo.Boards.TryGetValue(message.CommunicatorId, out BoardIo? boardIo))
                failures.Add($"communicator {message.CommunicatorId} (doesn't exist)");
            else if (!SendImmediateNow(boardIo, message.Bytes.AsSpan()))
                failures.Add($"'{boardIo.Communicator.Name}'");
        }
        return failures;
    }

    /// <summary>
    /// Checks that an immediate command's host action makes sense in the machine's current status,
    /// for example that only a paused machine is resumed, and that an automatic
    /// <see cref="ClearFaultsImmediateCommand"/> only clears faults the <see cref="MachineStatePredicted.FaultPolicy"/> allows.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="command">The immediate command to check.</param>
    /// <returns><see cref="Result.Success"/> if the action is allowed, otherwise the reason it isn't.</returns>
    private static Result ValidateHostAction(MachineIo machineIo, IImmediateCommand command)
    {
        MachineQueueStatus status = machineIo.GetStatus();
        Exception? statusError = command.HostAction switch
        {
            ImmediateHostAction.Pause when status != MachineQueueStatus.Running =>
                new InvalidOperationException($"Only a running machine can be paused but the machine is {status}."),
            ImmediateHostAction.Resume when status != MachineQueueStatus.Paused =>
                new InvalidOperationException($"Only a paused machine can be resumed but the machine is {status}."),
            ImmediateHostAction.ClearFaults when status is MachineQueueStatus.Running or MachineQueueStatus.Pausing or MachineQueueStatus.Paused =>
                new InvalidOperationException($"There are no faults to clear because the machine is {status}."),
            _ => null,
        };
        if (statusError is not null)
            return statusError;

        if (command.HostAction == ImmediateHostAction.ClearFaults)
        {
            string? lost = machineIo.Boards.Values.Where(boardIo => boardIo.IsLost)
                .Select(boardIo => $"'{boardIo.Communicator.Name}'").FirstOrDefault();
            if (lost is not null)
                return new InvalidOperationException($"Faults can't be cleared while {lost} is disconnected.");
            if (machineIo.Reinitializing)
                return new InvalidOperationException("Faults can't be cleared while the machine is being rebuilt.");
            if (machineIo.NeedsReinitialization)
                return new InvalidOperationException("The machine must be rebuilt (reinitialized) before it can run again.");
        }

        // Boards empty their command buffers when they clear faults, so commands sent before the fault must finish first.
        if (command.HostAction == ImmediateHostAction.ClearFaults && machineIo.InFlight.Count > 0)
            return new InvalidOperationException(
                $"Faults can't be cleared until the {machineIo.InFlight.Count} command(s) sent before the fault have finished.");

        if (command is ClearFaultsImmediateCommand { Automatic: true })
        {
            FaultPolicy policy = machineIo.Machine.CurrentState.FaultPolicy;
            List<FaultType> manualOnly = [.. machineIo.Machine.Faults.Active.Keys.Where(type => !policy.CanAutoClear(type))];
            if (manualOnly.Count > 0)
                return new InvalidOperationException(
                    $"Faults can't be cleared automatically because these must be cleared by a person: {string.Join(", ", manualOnly)}.");
        }

        return Result.Success;
    }

    /// <summary>
    /// Performs an immediate command's <see cref="IImmediateCommand.HostAction"/> on the host after its messages were sent.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="command">The immediate command that was sent.</param>
    private void ApplyHostAction(MachineIo machineIo, IImmediateCommand command)
    {
        double now = HostClock.NowSeconds;
        switch (command.HostAction)
        {
            case ImmediateHostAction.Pause:
                SetStatus(machineIo, MachineQueueStatus.Pausing, MachineQueueStatus.Pausing);
                machineIo.PauseRequestedAt = now;
                machineIo.BoardsYetToPause.Clear();
                machineIo.BoardsYetToPause.UnionWith(machineIo.Boards.Keys);
                foreach (BoardIo boardIo in machineIo.Boards.Values)
                    boardIo.ReportedMicrosteps = null;
                if (machineIo.BoardsYetToPause.Count <= 0)
                    FinishPause(machineIo);
                break;

            case ImmediateHostAction.Resume:
                SetStatus(machineIo, MachineQueueStatus.Running, MachineQueueStatus.Running);
                planner?.Post(new ResumePlanningMessage(machineIo.Id));
                break;

            case ImmediateHostAction.ClearFaults:
                // The boards clear their command buffers when they clear faults.
                foreach (BoardIo boardIo in machineIo.Boards.Values)
                    boardIo.ResetQueue(now);
                machineIo.SetTimeScale(1.0);
                machineIo.Machine.Faults.Clear([.. machineIo.Machine.Faults.Active.Keys]);
                SetStatus(machineIo, MachineQueueStatus.Running, MachineQueueStatus.Running);

                // Plan from the confirmed state, which may differ from the prediction the planner stopped at (for
                // example after a conditional command). Commands enqueued while faulted are kept.
                planner?.Post(new ResetToMessage(
                    machineIo.Id, machineIo.Machine.CurrentState, machineIo.Generation, [], machineIo.LastAcceptedBatchId));
                planner?.Post(new ResumePlanningMessage(machineIo.Id));
                break;

            case ImmediateHostAction.SetSpeedFactor when command is SetSpeedFactorImmediateCommand setSpeedFactor:
                ChangeSpeedFactor(machineIo, setSpeedFactor.Factor);
                break;

            case ImmediateHostAction.None:
                if (command is ILiveAdjustmentCommand liveAdjustmentCommand)
                    liveAdjustmentCommand.ApplyTo(machineIo.Machine.LiveAdjustments);
                break;
        }
    }

    /// <summary>
    /// Changes the speed factor S. Commands already sent, and unsent ones starting within
    /// <see cref="Constants.FROZEN_WINDOW_SECONDS"/>, are frozen: the boards' virtual clocks are set to
    /// k = min(1, S / m), where m is the highest speed factor a frozen move was planned at, from one shared tick.
    /// Unsent commands after them up to the next <see cref="QueuedCommand.IsStreamBoundary"/> are frozen too, since a
    /// <see cref="TrajectorySlice"/> can end mid-move. Every other unsent command, and everything the
    /// <see cref="Planner"/> holds, is planned again at S (carrying the motion on from the last kept move), behind a
    /// <see cref="RestoreTimeScaleCommand"/> that returns k to 1 where the first replanned command starts. If no
    /// boundary comes before the unsent commands run out, nothing is planned again or slowed: the planner solves what
    /// it has left at S.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="factor">The new speed factor S.</param>
    private void ChangeSpeedFactor(MachineIo machineIo, double factor)
    {
        double now = HostClock.NowSeconds;
        machineIo.Machine.LiveAdjustments.SetSpeedFactor(factor);

        // Everything sent is frozen. The front command has been running since the watchdog started timing it.
        double startsIn = 0;
        double highestPlannedFactor = 0;
        foreach (InFlightCommand inFlight in machineIo.InFlight)
        {
            startsIn += Math.Max(0, inFlight.QueuedCommand.RunTimeEstimate.Seconds);
            highestPlannedFactor = Math.Max(highestPlannedFactor, inFlight.QueuedCommand.PlannedSpeedFactor ?? 0);
        }
        if (machineIo.InFlight.Count > 0 && ReferenceEquals(machineIo.WatchdogFront.Command, machineIo.InFlight[0]))
            startsIn -= Math.Clamp(now - machineIo.WatchdogFront.Since, 0, Math.Max(0, machineIo.InFlight[0].QueuedCommand.RunTimeEstimate.Seconds));

        // Unsent commands starting within the frozen window are kept, and after them every command up to the next point
        // the motion can be planned again from (a stream boundary: a slice can end in the middle of a move); the rest
        // are planned again, without their slices, which are made again. Old restores are dropped wherever they are,
        // since a new one follows the frozen moves if they are slowed.
        QueuedCommand? beingSent = machineIo.CommandBeingSent?.QueuedCommand;
        List<QueuedCommand> kept = [];
        List<ICommand> toReplan = [];
        bool atBoundary = machineIo.InFlight.Count <= 0 || machineIo.InFlight[^1].QueuedCommand.IsStreamBoundary;
        foreach (QueuedCommand queuedCommand in machineIo.ReadyToSend)
        {
            if (ReferenceEquals(queuedCommand, beingSent))
                continue;
            if (toReplan.Count > 0 || (startsIn >= Constants.FROZEN_WINDOW_SECONDS && atBoundary))
                toReplan.Add(queuedCommand.Command);
            else
            {
                atBoundary = queuedCommand.IsStreamBoundary;
                if (queuedCommand.Command is RestoreTimeScaleCommand)
                    continue;
                kept.Add(queuedCommand);
                startsIn += Math.Max(0, queuedCommand.RunTimeEstimate.Seconds);
                highestPlannedFactor = Math.Max(highestPlannedFactor, queuedCommand.PlannedSpeedFactor ?? 0);
            }
        }
        toReplan.RemoveAll(command => command is RestoreTimeScaleCommand or TrajectorySlice);

        // Everything unsent starts within the window, or the last of it ends mid-move: nothing can be planned again
        // here, so the planner just solves what it has left at the new factor.
        if (toReplan.Count <= 0 && !atBoundary)
            return;

        machineIo.KeepUnsentCommands(kept);

        double timeScale = highestPlannedFactor > 0
            ? Math.Clamp(factor / highestPlannedFactor, Constants.MIN_TIME_SCALE, 1.0)
            : 1.0;
        if (timeScale != machineIo.TimeScale)
            SendTimeScale(machineIo, timeScale, now + Constants.TIME_SCALE_SWITCH_LEAD_SECONDS);

        // Every kept command runs at k, including ones kept by an earlier change.
        machineIo.SetTimeScale(timeScale);

        // Plan from the last kept command. Nothing is planned past an unresolved barrier, so a kept one stays pending.
        List<QueuedCommand> unresolved = machineIo.GetUnresolvedCommands();
        MachineStatePredicted planFrom = unresolved.Count > 0 && unresolved[^1].ResultantMachine is { } last
            ? last
            : machineIo.Machine.CurrentState;
        QueuedCommand? barrier = unresolved.LastOrDefault(queuedCommand =>
            Planner.IsBarrier(queuedCommand.Command));

        planner?.Post(new ResetToMessage(
            machineIo.Id,
            planFrom,
            machineIo.Generation,
            toReplan,
            machineIo.LastAcceptedBatchId,
            IsReplan: true,
            Barrier: barrier,
            RestoreTimeScale: timeScale < 1.0,
            ContinueAfter: unresolved.LastOrDefault(queuedCommand => queuedCommand.Command is MoveCommand) ?? machineIo.LastResolvedMove));
    }

    /// <summary>
    /// Logs a board's measured clock the first time it is fitted, so a new board's clock can be checked.
    /// </summary>
    /// <param name="machineIo">The board's machine.</param>
    /// <param name="clockSync">The board's clock sync, just fitted.</param>
    /// <param name="source">The board's name, for the log.</param>
    private static void LogClockSynced(MachineIo machineIo, ClockSync clockSync, string source)
    {
        double ppm = (clockSync.FrequencyHz / clockSync.NominalFrequencyHz - 1) * 1e6;
        machineIo.Machine.CurrentState.ResultMessageLogger.Log(
            $"{source}: clock synced at {clockSync.FrequencyHz:F1} Hz ({ppm:+0;-0;0} ppm from nominal), " +
            $"best round trip {clockSync.BestRoundTripSeconds * 1000:F2} ms.");
    }

    /// <summary>
    /// Checks the restart id and communication-timeout flag of a <see cref="CommandCode.CLOCK_SYNC_RESPONSE"/>. A board
    /// that rebooted or whose timeout fired lost its configuration or shut down, so the machine must be rebuilt: the
    /// board is treated as lost and then reconnected. A reboot is usually found first by the board's new link session.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board.</param>
    /// <param name="restartId">The restart id it reported.</param>
    /// <param name="timeoutFired">Whether its communication timeout fired.</param>
    /// <param name="source">Description of the board, for the log.</param>
    /// <returns>True if the response must not be used as a clock sample.</returns>
    private bool CheckRestart(MachineIo machineIo, BoardIo boardIo, uint restartId, bool timeoutFired, string source)
    {
        bool rebooted = boardIo.RestartId is uint knownId && knownId != restartId;
        boardIo.RestartId = restartId;

        // A rebuild resets every board, so whatever they report meanwhile is the new starting point.
        if (rebooted)
            boardIo.ClockSync = new ClockSync();
        if (machineIo.Reinitializing)
            return rebooted;
        if (!rebooted && (!timeoutFired || machineIo.NeedsReinitialization))
            return false;

        BoardRestarted(machineIo, boardIo, source,
            rebooted ? "the board restarted" : "the board's communication timeout fired and it shut down");
        return true;
    }

    /// <summary>
    /// Handles a board that restarted or shut down on its own: it lost its configuration, so the machine must be
    /// rebuilt. The board is treated as lost and then reconnected, which starts the rebuild.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board.</param>
    /// <param name="source">Description of the board, for the log.</param>
    /// <param name="reason">What happened, for the log.</param>
    private void BoardRestarted(MachineIo machineIo, BoardIo boardIo, string source, string reason)
    {
        // Its next restart id and clock are the new starting point.
        boardIo.RestartId = null;
        boardIo.ClockSync = new ClockSync();
        boardIo.ForgetIdentity();
        if (boardIo.IdentifyWaiters.Count > 0)
            RequestIdentity(boardIo);
        machineIo.NeedsReinitialization = true;
        ForgetBoardIoDevices(machineIo, boardIo.Communicator.Id);
        if (!boardIo.IsLost)
            BoardLost(machineIo, boardIo, reason);
        else
            machineIo.Machine.CurrentState.ResultMessageLogger.Log($"{source}: {reason}, so the machine must be rebuilt.");
        Reconnected(machineIo, boardIo, source);
    }

    /// <summary>
    /// Marks a board as lost: it is polled every <see cref="Constants.LOST_BOARD_POLL_SECONDS"/> and keeps its
    /// communicator id. A running machine keeps running (<see cref="CheckRecoveryDeadlines"/> cancels what the board
    /// doesn't get in time); otherwise, or if the machine must be rebuilt, it stops
    /// (<see cref="FaultType.CommunicationFailed"/>). The machine's other boards keep their heaters and positions for
    /// <see cref="Constants.COMMUNICATION_HOLD_SECONDS"/>.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The lost board.</param>
    /// <param name="reason">How the loss was noticed, for the log.</param>
    private void BoardLost(MachineIo machineIo, BoardIo boardIo, string reason)
    {
        if (boardIo.IsLost)
            return;

        double now = HostClock.NowSeconds;
        boardIo.LostSince = now;
        boardIo.LastPolledAt = now;
        boardIo.ClockSync.RequestSentAt = null;
        if (machineIo.BoardsYetToStop.Remove(boardIo.Communicator.Id) && machineIo.BoardsYetToStop.Count <= 0)
            FinishStop(machineIo);
        if (machineIo.Reinitializing)
            machineIo.NeedsReinitialization = true;

        string message = $"lost communication with '{boardIo.Communicator.Name}' ({reason})";
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        if (machineIo.SendStatus == MachineQueueStatus.Running && !machineIo.NeedsReinitialization)
            logger.Log($"Warning: {message}. The machine keeps running: if the board isn't back " +
                $"{Constants.RECOVERY_DEADLINE_SECONDS * 1000:0} ms before a command it hasn't received is due, that command " +
                "and everything after it are cancelled on every board.");
        else if (machineIo.SendStatus is MachineQueueStatus.Running or MachineQueueStatus.Pausing or MachineQueueStatus.Paused)
            Fault(machineIo, null, FaultType.CommunicationFailed, message);
        else
            LatchFault(machineIo, FaultType.CommunicationFailed, message);

        machineIo.Machine.CurrentState.ResultMessageLogger.Log(
            $"The other boards keep their heaters and positions for {Constants.COMMUNICATION_HOLD_SECONDS / 60:0.#} min " +
            $"while '{boardIo.Communicator.Name}' is polled every {Constants.LOST_BOARD_POLL_SECONDS:0.#} s.");
    }

    /// <summary>
    /// A lost board answered. If the host still tracks everything it holds, it carries on (the link resends what it
    /// missed). Otherwise whatever it still had queued is discarded (<see cref="CommandCode.PAUSE"/>). Once every board
    /// is back, the machine is rebuilt if it must be, and otherwise waits for faults to be cleared, if any.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardIo">The board that answered.</param>
    /// <param name="source">Description of the board, for the log.</param>
    private void Reconnected(MachineIo machineIo, BoardIo boardIo, string source)
    {
        double now = HostClock.NowSeconds;
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        boardIo.LostSince = double.NaN;
        boardIo.LastHeardAt = now;

        if (machineIo.HoldExpired)
            machineIo.NeedsReinitialization = true;

        // Nothing it holds was discarded, so it carries on, and its link sends it whatever it missed.
        if (!boardIo.PositionsUncertain && !machineIo.NeedsReinitialization)
            logger.Log($"Warning: {source} answered again. It carries on where it was and is sent what it missed.");
        else
        {
            SendImmediateNow(boardIo, EncodeWithoutFields(CommandCode.PAUSE));
            boardIo.ResetQueue(now);
            logger.Log($"Reconnected to {source}.");
        }

        // The board may have run commands the host discarded when it was lost. Its answer to the PAUSE says where its
        // steppers stopped, and the axes are moved there (FinishStop) once it is at rest.
        if (boardIo.PositionsUncertain && !machineIo.NeedsReinitialization)
        {
            boardIo.ReportedMicrosteps = null;
            machineIo.BoardsYetToStop.Add(boardIo.Communicator.Id);
            logger.Log("Commands were running when the board was lost, so it may have run some on its own: the axes " +
                "move to where its steppers stop once it reports them.");
        }
        boardIo.PositionsUncertain = false;

        if (machineIo.Boards.Values.Any(other => other.IsLost))
        {
            logger.Log("Waiting for the machine's other lost boards.");
            return;
        }

        if (machineIo.NeedsReinitialization)
            StartReinitialization(machineIo, null);
        else if (machineIo.Machine.Faults.Any)
            logger.Log("Every board is connected again. Clear faults to continue.");
    }

    /// <summary>
    /// Once a board has been lost for <see cref="Constants.COMMUNICATION_HOLD_SECONDS"/>, turns the machine's other boards
    /// off (heaters and motors, with an emergency stop), like the lost board does on its side. The machine is rebuilt
    /// when the board returns.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void CheckCommunicationHold(MachineIo machineIo)
    {
        double lostSince = machineIo.LostSince;
        if (double.IsNaN(lostSince) || machineIo.HoldExpired ||
            HostClock.NowSeconds - lostSince < Constants.COMMUNICATION_HOLD_SECONDS)
            return;

        machineIo.HoldExpired = true;
        machineIo.NeedsReinitialization = true;
        if (machineIo.SendStatus is MachineQueueStatus.Running or MachineQueueStatus.Pausing or MachineQueueStatus.Paused)
            Fault(machineIo, null, FaultType.CommunicationFailed,
                $"a board has been lost for {Constants.COMMUNICATION_HOLD_SECONDS / 60:0.#} min");
        foreach (BoardIo boardIo in machineIo.Boards.Values.Where(boardIo => !boardIo.IsLost))
            SendImmediateNow(boardIo, EncodeWithoutFields(CommandCode.EMERGENCY_STOP));
        // The boards were paused when the board was lost, so they stopped at rest: only the power is gone.
        machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithAxesUnpowered().WithHeatersOff();
        machineIo.Machine.LiveAdjustments.Clear();
        machineIo.Machine.CurrentState.ResultMessageLogger.Log(
            $"Error: a board has been lost for {Constants.COMMUNICATION_HOLD_SECONDS / 60:0.#} min, so the other boards' " +
            "heaters and motors were turned off. The machine will be rebuilt when the board returns.");
    }

    /// <summary>
    /// Rebuilds the machine: every board is reset (<see cref="CommandCode.RESET"/>), the machine starts again from an
    /// empty state (keeping its triggers), every unresolved and pending command is discarded, faults are cleared and the
    /// initialization routine runs on a thread-pool thread. All axes end up unhomed.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="waiter">Completed when the routine finishes, or null.</param>
    private void StartReinitialization(MachineIo machineIo, TaskCompletionSource<Result>? waiter)
    {
        if (waiter is not null)
            machineIo.ReinitializationWaiters.Add(waiter);
        if (machineIo.Reinitializing)
            return;

        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        string? lost = machineIo.Boards.Values.Where(boardIo => boardIo.IsLost)
            .Select(boardIo => $"'{boardIo.Communicator.Name}'").FirstOrDefault();
        if (lost is not null)
        {
            CompleteReinitializationWaiters(machineIo, new InvalidOperationException($"The machine can't be rebuilt while {lost} is disconnected."));
            return;
        }

        if (machineIo.Initialize is not Func<Task<Result>> initialize)
        {
            machineIo.NeedsReinitialization = false;
            string message = "the machine must be rebuilt but no initialization routine was given to AddMachineQueue";
            Fault(machineIo, null, FaultType.InitializationFailed, message);
            CompleteReinitializationWaiters(machineIo, new InvalidOperationException($"The {message}."));
            return;
        }

        double now = HostClock.NowSeconds;
        machineIo.NeedsReinitialization = false;
        machineIo.HoldExpired = false;
        machineIo.Reinitializing = true;

        SendToAllBoards(machineIo, CommandCode.RESET);
        // The boards stop watching their inputs, and the outputs are set again (or not) by the rebuild.
        machineIo.Machine.Measured.ForgetIoDevices();
        foreach (BoardIo boardIo in machineIo.Boards.Values)
        {
            boardIo.RestartId = null;
            boardIo.ClockSync = new ClockSync();
            boardIo.HeartbeatArmed = false;
            boardIo.LastHeardAt = now;
            boardIo.ReportedMicrosteps = null;
        }
        machineIo.DiscardUnresolvedCommands(now);
        machineIo.StepperSubsteps.Clear();
        machineIo.StepperOrigins.Clear();
        machineIo.InterruptedCommands.Clear();

        MachineStatePredicted old = machineIo.Machine.CurrentState;
        MachineStatePredicted empty = new(old.Name, old.DisplayUnits, old.ResultMessageLogger, old.MotionSystem.Precisions)
        {
            Triggers = old.Triggers,
            Scripts = old.Scripts,
            ActiveToolId = old.ActiveToolId,
            InactiveEntities = old.InactiveEntities,
        };
        machineIo.Machine.CurrentState = empty;
        machineIo.Machine.LiveAdjustments.Clear();

        List<FaultType> cleared = [.. machineIo.Machine.Faults.Active.Keys];
        machineIo.Machine.Faults.Clear(cleared);
        SetStatus(machineIo, MachineQueueStatus.Running, MachineQueueStatus.Running);
        planner?.Post(new ResetToMessage(machineIo.Id, empty, machineIo.Generation, null, machineIo.LastAcceptedBatchId));
        planner?.Post(new ResumePlanningMessage(machineIo.Id));

        logger.Log("Rebuilding the machine: every board was reset and queued commands were discarded" +
            (cleared.Count > 0 ? $"; cleared faults: {string.Join(", ", cleared)}" : "") + ".");

        uint machineId = machineIo.Id;
        Task.Run(async () =>
        {
            Result result;
            try
            {
                result = await initialize();
            }
            catch (Exception ex)
            {
                result = ex;
            }
            Post(new InitializationFinishedMessage(machineId, result));
        });
    }

    /// <summary>
    /// Handles the end of the initialization routine. A failure latches <see cref="FaultType.InitializationFailed"/>,
    /// which isn't retried automatically.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="result">What the routine returned.</param>
    private void FinishReinitialization(MachineIo machineIo, Result result)
    {
        machineIo.Reinitializing = false;
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        if (result.IsError)
        {
            Fault(machineIo, null, FaultType.InitializationFailed, $"the initialization routine failed: {result.Exception.Message}");
            logger.Log("Fix the cause, then reinitialize the machine.");
        }
        else
            logger.Log("The machine was rebuilt. All axes must be homed again.");

        CompleteReinitializationWaiters(machineIo, result);

        // A board was lost or rebooted while the routine ran.
        if (machineIo.NeedsReinitialization && !machineIo.Boards.Values.Any(boardIo => boardIo.IsLost))
            StartReinitialization(machineIo, null);
    }

    /// <summary>
    /// Completes every <see cref="MachineIo.ReinitializationWaiters"/> entry.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="result">The result to complete them with.</param>
    private static void CompleteReinitializationWaiters(MachineIo machineIo, Result result)
    {
        foreach (TaskCompletionSource<Result> waiter in machineIo.ReinitializationWaiters)
            waiter.TrySetResult(result);
        machineIo.ReinitializationWaiters.Clear();
    }

    /// <summary>
    /// Tells every board to ramp its virtual clock to a new rate k, starting at the same moment on every synced board.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="timeScale">The new rate k.</param>
    /// <param name="atHostSeconds">Host time at which every board starts ramping. Boards whose clocks aren't synced
    /// start as soon as the message arrives.</param>
    private static void SendTimeScale(MachineIo machineIo, double timeScale, double atHostSeconds)
    {
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        List<BoardMessage> messages = [];
        foreach (Board board in machineIo.Machine.CurrentState.Entities.Boards.Values.DistinctBy(board => board.CommunicatorId)
            .Where(board => machineIo.Boards.ContainsKey(board.CommunicatorId)))
        {
            ulong atTick = machineIo.Boards.TryGetValue(board.CommunicatorId, out BoardIo? boardIo) &&
                boardIo.ClockSync.IsSynced
                ? boardIo.ClockSync.HostToBoardTicks(atHostSeconds)
                : 0;
            Result<BoardMessage> message = SetSpeedFactorImmediateCommand.CreateTimeScaleMessage(
                board, CommandCode.SET_TIME_SCALE_NOW, timeScale, atTick);
            if (message.IsError)
                logger.Log($"Warning: couldn't create the time scale message for board '{board.Name}': {message.Exception.Message}");
            else
                messages.Add(message.Value);
        }

        List<string> failures = SendImmediateMessages(machineIo, messages);
        if (failures.Count > 0)
            logger.Log($"Warning: the new speed couldn't be sent to: {string.Join(", ", failures)}. Moves already sent run at their old speed.");
    }
}
