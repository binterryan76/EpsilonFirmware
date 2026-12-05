using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Communication;
using EpsilonCore.Display;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Faults;
using GenericHelpers;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace EpsilonCore.Engine;

/// <summary>
/// Talks to every machine's boards on one dedicated thread: sends planned commands as buffer space allows, processes
/// received packets, resolves completed commands, keeps board clocks synchronized, runs the watchdogs and applies
/// immediate commands, pauses and faults. It owns every <see cref="MachineIo"/>, so nothing it does needs a lock.
/// Other threads talk to it only through its inbox (<see cref="Post"/>). It never polls: it waits for a message or for
/// its next deadline (watchdog, pause confirmation timeout or clock sync request).
/// </summary>
/// <param name="engineLogger">Logger for errors not related to a specific machine.</param>
internal class IoManager(IResultMessageLogger engineLogger)
{
    /// <summary>
    /// The earliest a scheduled command is set to start, measured from when it is sent.
    /// Leaves time for the data packet to reach the board.
    /// </summary>
    private const double SCHEDULE_LEAD_SECONDS = 0.1;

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
    /// Sends immediate data packets and returns the names of the communicators they couldn't be sent with.
    /// Safe to call from any thread because <see cref="ICommunicator.Send"/> is thread-safe.
    /// </summary>
    /// <param name="machineIo">The machine whose communicators send the data packets.</param>
    /// <param name="dataPackets">Data packets to send.</param>
    /// <returns>Names of the communicators the data packets couldn't be sent with. Empty if every packet was sent.</returns>
    public static List<string> SendImmediateDataPackets(MachineIo machineIo, IEnumerable<DataPacket> dataPackets)
    {
        List<string> failures = [];
        foreach (DataPacket dataPacket in dataPackets)
        {
            if (!machineIo.Communicators.TryGetValue(dataPacket.CommunicatorId, out ICommunicator? communicator))
                failures.Add($"communicator {dataPacket.CommunicatorId} (doesn't exist)");
            else if (!communicator.Send(dataPacket))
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
    /// confirmation timeout or clock sync request across every machine, capped at <see cref="MAX_WAIT_MILLISECONDS"/>.
    /// Everything else (buffer space, completions, new commands) arrives as a message.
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

            if (machineIo.SendStatus == MachineQueueStatus.Running && machineIo.InFlight.Count > 0)
            {
                InFlightCommand front = machineIo.InFlight[0];
                if (ReferenceEquals(machineIo.WatchdogFront.Command, front) && front.AllPacketsSent)
                    deadline = Math.Min(deadline, machineIo.WatchdogFront.Since + GetAllowedSeconds(front));
            }

            foreach (BoardState boardState in machineIo.BoardStates.Values)
            {
                if (boardState.IsLost)
                {
                    deadline = Math.Min(deadline, boardState.LastPolledAt + Constants.LOST_BOARD_POLL_SECONDS);
                    continue;
                }

                if (FindBoard(machineIo.Machine.CurrentState, boardState.Communicator.Id) is null)
                    continue;

                ClockSync clockSync = boardState.ClockSync;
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
            PacketReceivedMessage m => m.Communicator.MachineId,
            PlannedCommandsMessage m => m.MachineId,
            PlanFailedMessage m => m.MachineId,
            PlannerIdleMessage m => m.MachineId,
            SendImmediateMessage m => m.MachineId,
            EmergencyStopSentMessage m => m.MachineId,
            ReinitializeMessage m => m.MachineId,
            InitializationFinishedMessage m => m.MachineId,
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
    /// Shuts a machine's boards down safely (an emergency stop stops motion and turns heaters and motors off) and
    /// disconnects its communicators.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void ShutDown(MachineIo machineIo)
    {
        SendToAllBoards(machineIo, CommandCode.EMERGENCY_STOP);
        ApplyEmergencyStop(machineIo, "The engine was shut down");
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
                machineIo.BoardStates[add.Communicator.Id] = new BoardState(add.Communicator)
                {
                    ScheduledEndHostSeconds = HostClock.NowSeconds
                };
                break;

            case PacketReceivedMessage received:
                ProcessDataPacket(machineIo, received.Communicator, received.DataPacket);
                break;

            case ReinitializeMessage reinitialize:
                StartReinitialization(machineIo, reinitialize.Completion);
                break;

            case InitializationFinishedMessage finished:
                FinishReinitialization(machineIo, finished.Result);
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
                if (failed.FaultType == FaultType.CommandInvalid)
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
                    planner?.Post(new WaitForCompletionMessage(machineIo.Id, idle.Completion));
                else if (idle.Generation != machineIo.Generation || machineIo.GetStatus() != MachineQueueStatus.Running)
                    idle.Completion.TrySetResult(new InvalidOperationException(
                        $"Not every command completed: the machine is {machineIo.GetStatus()}."));
                else
                    machineIo.CompletionWaiters.Add(idle.Completion);
                break;

            case SendImmediateMessage immediate:
                immediate.Completion.TrySetResult(SendImmediate(machineIo, immediate.Command, immediate.DataPackets));
                break;

            case EmergencyStopSentMessage emergencyStop:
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
    /// Keeps the clocks synchronized, runs the watchdogs, sends what fits in the boards' buffers and completes
    /// <see cref="EpsilonEngine.WhenAllCommandsComplete"/> calls whose commands have all resolved.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void ServiceMachine(MachineIo machineIo)
    {
        MaintainClockSync(machineIo);
        CheckCommunicationHold(machineIo);
        CheckWatchdogs(machineIo);
        SendSomeQueuedCommands(machineIo);
        machineIo.PublishRunTime();

        if (machineIo.CompletionWaiters.Count > 0 && machineIo.IsIdle)
        {
            foreach (TaskCompletionSource<Result> completion in machineIo.CompletionWaiters)
                completion.TrySetResult(Result.Success);
            machineIo.CompletionWaiters.Clear();
        }
    }

    /// <summary>
    /// Handles a data packet received from a board.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="communicator">The communicator the data packet came from.</param>
    /// <param name="dataPacket">The received data packet.</param>
    private void ProcessDataPacket(MachineIo machineIo, ICommunicator communicator, DataPacket dataPacket)
    {
        MachineStatePredicted machine = machineIo.Machine.CurrentState;
        IResultMessageLogger logger = machine.ResultMessageLogger;

        bool boardFound = machine.Entities.Boards.TryGetValue(communicator.BoardId, out Board? board);
        string dataPacketSource;
        if (boardFound && board is not null)
            dataPacketSource = $"{machine.Name} (board {board.Id})";
        else
            dataPacketSource = $"{machine.Name} (communicator {communicator.Id})";

        Result<CommandCode> commandCode = dataPacket.CommandCode.ToCommandCode();

        // If unrecognized command code is received, log and continue
        if (commandCode.IsError)
        {
            logger.Log($"Unregocnized command code received from {dataPacketSource}: {dataPacket.CommandCode}.");
            logger.Log(commandCode.Exception.Message);
            return;
        }

        machineIo.BoardStates.TryGetValue(communicator.Id, out BoardState? boardState);
        if (boardState is not null)
        {
            boardState.LastHeardAt = HostClock.NowSeconds;

            // A clock sync response says whether the board rebooted, so it decides how the board rejoins.
            if (boardState.IsLost && commandCode.Value != CommandCode.CLOCK_SYNC_RESPONSE)
                Reconnected(machineIo, boardState, dataPacketSource);
        }

        // TODO: add validation on data length for each command code type
        switch (commandCode.Value)
        {
            case CommandCode.DISPLAY_TEXT:
                {
                    string message = System.Text.Encoding.ASCII.GetString(dataPacket.Payload);
                    logger.Log($"Message from {dataPacketSource}:\n\t{message}.");
                    break;
                }
            case CommandCode.COMMAND_COMPLETE:
                {
                    CompletePacket(machineIo, boardState, CommandOutcome.FromCommandComplete(dataPacket), dataPacketSource);
                    break;
                }
            case CommandCode.COMMAND_RESULT:
                {
                    Result<CommandOutcome> outcome = CommandOutcome.FromCommandResult(dataPacket);
                    if (outcome.IsError)
                    {
                        logger.Log($"Invalid command result for command {dataPacket.SequenceNumber} from {dataPacketSource}: {outcome.Exception.Message}");
                        return;
                    }
                    CompletePacket(machineIo, boardState, outcome.Value, dataPacketSource);
                    break;
                }
            case CommandCode.BUFFER_BYTES_FREED:
                {
                    if (dataPacket.Payload.Length < sizeof(uint))
                    {
                        logger.Log($"Invalid {nameof(CommandCode.BUFFER_BYTES_FREED)} from {dataPacketSource}: payload must be {sizeof(uint)} bytes.");
                        return;
                    }
                    boardState?.FreeBufferBytes(BitConverter.ToUInt32(dataPacket.Payload[..sizeof(uint)]));
                    break;
                }
            case CommandCode.CLOCK_SYNC_RESPONSE:
                {
                    double receivedAt = HostClock.NowSeconds;
                    if (boardState is null)
                        return;

                    double? sentAt = boardState.ClockSync.RequestSentAt;
                    boardState.ClockSync.RequestSentAt = null;
                    if (dataPacket.Payload.Length < sizeof(ulong))
                    {
                        logger.Log($"Invalid {nameof(CommandCode.CLOCK_SYNC_RESPONSE)} from {dataPacketSource}: payload must be {sizeof(ulong)} bytes.");
                        return;
                    }

                    // Answering clock sync makes the board's silence meaningful from now on.
                    boardState.HeartbeatArmed = true;
                    if (CheckRestart(machineIo, boardState, dataPacket.Payload, dataPacketSource))
                        return;
                    if (boardState.IsLost)
                    {
                        Reconnected(machineIo, boardState, dataPacketSource);
                        return;
                    }

                    if (sentAt is double requestSentAt)
                        boardState.ClockSync.AddSample(requestSentAt, receivedAt, BitConverter.ToUInt64(dataPacket.Payload[..sizeof(ulong)]));
                    break;
                }
            case CommandCode.STATUS_REPORT:
                {
                    Result<BoardStatus> status = BoardStatus.FromDataPacket(machineIo.Id, dataPacket);
                    if (status.IsError)
                    {
                        logger.Log($"Invalid status report from {dataPacketSource}: {status.Exception.Message}");
                        return;
                    }
                    ProcessBoardStatus(machineIo, boardState, status.Value, dataPacketSource);
                    break;
                }
            case CommandCode.ERROR:
                {
                    // log errors from microcontroller
                    // TODO: require board restart?
                    byte[] allData = [.. dataPacket.AllData];
                    if (allData.Length <= DataPacket.PAYLOAD_INDEX)
                    {
                        logger.Log($"Error with command {dataPacket.SequenceNumber} on {dataPacketSource}.");
                        return;
                    }
                    Result<BoardErrorCode> errorCode = allData[3].ToBoardErrorCode();
                    if (errorCode.IsError)
                    {
                        logger.Log($"Unrecognized error with command {dataPacket.SequenceNumber} on {dataPacketSource}.");
                        logger.Log(errorCode.Exception.Message);
                        return;
                    }
                    if (allData.Length < 4 + sizeof(UInt32))
                    {
                        logger.Log($"Error with command {dataPacket.SequenceNumber} on {dataPacketSource}:\n\t{errorCode.Value.DisplayMessage()}");
                        return;
                    }
                    UInt32 lineNumber = BitConverter.ToUInt32(allData, 4);
                    string fileName = BitConverter.ToString(allData, 4 + sizeof(UInt32));
                    logger.Log($"Error with command {dataPacket.SequenceNumber} on {dataPacketSource}:\n\t{fileName} line {lineNumber}\n\t{errorCode.Value.DisplayMessage()}");

                    break;
                }
            default:
                {
                    logger.Log($"Unexpected {commandCode.Value} message received from {dataPacketSource}.");
                    break;
                }
        }
    }

    /// <summary>
    /// Records that a board finished one of a command's data packets and resolves any commands that are now complete.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardState">Bookkeeping for the board the message came from, or null if it isn't known.</param>
    /// <param name="outcome">The reported result.</param>
    /// <param name="dataPacketSource">Description of the sender, for the log.</param>
    private void CompletePacket(MachineIo machineIo, BoardState? boardState, CommandOutcome outcome, string dataPacketSource)
    {
        if (boardState is null ||
            !boardState.InFlightBySequenceNumber.Remove(outcome.SequenceNumber, out InFlightCommand? inFlightCommand))
        {
            // After a stop or pause, completions for discarded commands can still arrive.
            if (machineIo.SendStatus is MachineQueueStatus.Running or MachineQueueStatus.Pausing)
                machineIo.Machine.CurrentState.ResultMessageLogger.Log(
                    $"Warning: Command {outcome.SequenceNumber} completed on {dataPacketSource} but no command with that sequence number was in flight.");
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

            machineIo.InFlight.RemoveAt(0);
            machineIo.CountResolved(queuedCommand);
            machineIo.Machine.CurrentState = resolvedMachine;
            QueuedCommand resolvedCommand = queuedCommand with { ResultantMachine = resolvedMachine };
            machineIo.PublishEvent(new CommandResolvedEvent(resolvedCommand));
        }
    }

    /// <summary>
    /// Stops the machine after a sent command failed: the other boards are paused (which discards their buffers),
    /// every unresolved command is discarded and the machine waits for a <see cref="ClearFaultsCommand"/>.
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

        SendToAllBoards(machineIo, CommandCode.PAUSE);
        DiscardEverything(machineIo);
        SetStatus(machineIo, MachineQueueStatus.Stopped, MachineQueueStatus.Stopped);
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
    /// Stops every board after a command was sent to some of its boards but couldn't be sent to the rest.
    /// The protocol can't take back a sent packet, so the boards that received their part would run it alone.
    /// The boards are paused, every unresolved command is discarded and all axes must be homed again.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="failedCommand">The command that was partly sent.</param>
    /// <param name="message">Why the rest couldn't be sent, for the log.</param>
    private void FaultPartlySentCommand(MachineIo machineIo, QueuedCommand failedCommand, string message)
    {
        // Unhome before faulting so the planner is reset to the unhomed state.
        machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithAllAxesUnhomed();
        LatchFault(machineIo, FaultType.PositionLost, "A command was sent to only some of its boards");
        Fault(machineIo, failedCommand, FaultType.CommunicationFailed,
            $"{message} after other boards already received part of the command, so all axes must be homed again");
    }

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
    /// Sends an immediate command code with no payload to every board, ignoring failures.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="commandCode">Immediate command code to send.</param>
    private static void SendToAllBoards(MachineIo machineIo, CommandCode commandCode)
    {
        foreach (ICommunicator communicator in machineIo.Communicators.Values)
        {
            Result<DataPacket> dataPacket = DataPacket.New(communicator.Id, 0, commandCode, []);
            if (dataPacket.IsSuccess)
                communicator.Send(dataPacket.Value);
        }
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
            if (!machineIo.BoardStates.TryGetValue(communicatorId, out BoardState? state))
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
    /// Handles a <see cref="CommandCode.STATUS_REPORT"/>: finishes a pause once every board has paused,
    /// and stops the machine if a board reports it stopped on its own.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardState">Bookkeeping for the board the message came from, or null if it isn't known.</param>
    /// <param name="status">The reported status.</param>
    /// <param name="dataPacketSource">Description of the sender, for the log.</param>
    private void ProcessBoardStatus(MachineIo machineIo, BoardState? boardState, BoardStatus status, string dataPacketSource)
    {
        if (boardState is not null)
            machineIo.Machine.Measured.SetBoardStatus(status);

        machineIo.PublishEvent(new BoardStatusEvent(status));

        switch (status.State)
        {
            case BoardRunState.Paused when machineIo.SendStatus == MachineQueueStatus.Pausing:
                machineIo.BoardsYetToPause.Remove(status.CommunicatorId);
                if (machineIo.BoardsYetToPause.Count <= 0)
                    FinishPause(machineIo);
                break;

            // The board stopped on its own, for example from a hardware emergency stop button.
            case BoardRunState.EmergencyStopped when machineIo.SendStatus != MachineQueueStatus.EmergencyStopped:
                SendToAllBoards(machineIo, CommandCode.EMERGENCY_STOP);
                ApplyEmergencyStop(machineIo, $"{dataPacketSource} reported an emergency stop");
                break;

            case BoardRunState.Faulted when machineIo.SendStatus is MachineQueueStatus.Running or MachineQueueStatus.Pausing:
                Fault(machineIo, null, FaultType.BoardFault, $"{dataPacketSource} reported a fault");
                break;
        }
    }

    /// <summary>
    /// Called once every board has confirmed it paused. The boards discarded every command they hadn't started,
    /// so those commands (and everything not sent yet) are planned again, in order, when the machine resumes.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void FinishPause(MachineIo machineIo)
    {
        List<ICommand> commandsToRunAgain = [];
        bool commandSplitAcrossBoards = false;

        foreach (InFlightCommand inFlightCommand in machineIo.InFlight)
        {
            // A command some boards finished but that didn't resolve means boards stopped at different points.
            if (inFlightCommand.CompletedPacketCount > 0)
                commandSplitAcrossBoards = true;
            commandsToRunAgain.Add(inFlightCommand.QueuedCommand.Command);
        }

        foreach (QueuedCommand queuedCommand in machineIo.ReadyToSend)
            if (!machineIo.InFlight.Any(inFlight => ReferenceEquals(inFlight.QueuedCommand, queuedCommand)))
                commandsToRunAgain.Add(queuedCommand.Command);

        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;

        if (commandSplitAcrossBoards)
        {
            machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithAllAxesUnhomed();
            DiscardEverything(machineIo);
            LatchFault(machineIo, FaultType.PositionLost,
                "The pause stopped boards partway through a command that spans several boards");
            SetStatus(machineIo, MachineQueueStatus.Stopped, MachineQueueStatus.Stopped);
            logger.Log("Error: the pause stopped boards partway through a command that spans several boards. " +
                "Queued commands were discarded and all axes must be homed again. Clear faults to continue.");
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
        machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithAllAxesUnhomed();
        DiscardEverything(machineIo);
        machineIo.Machine.LiveAdjustments.Clear();
        SetStatus(machineIo, MachineQueueStatus.EmergencyStopped, MachineQueueStatus.EmergencyStopped);
        machineIo.Machine.CurrentState.ResultMessageLogger.Log(
            $"{reason}. All queued commands were discarded and all axes must be homed again. Clear faults to continue.");
    }

    /// <summary>
    /// Periodically sends <see cref="CommandCode.CLOCK_SYNC_REQUEST"/> to every board whose <see cref="Board"/>
    /// has been added to the machine.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private void MaintainClockSync(MachineIo machineIo)
    {
        double now = HostClock.NowSeconds;
        foreach (BoardState boardState in machineIo.BoardStates.Values.ToList())
        {
            ClockSync clockSync = boardState.ClockSync;

            // A lost board is polled with clock sync requests; any reply brings it back.
            if (boardState.IsLost)
            {
                if (now - boardState.LastPolledAt < Constants.LOST_BOARD_POLL_SECONDS)
                    continue;
                boardState.LastPolledAt = now;
                Result<DataPacket> poll = DataPacket.New(boardState.Communicator.Id, 0, CommandCode.CLOCK_SYNC_REQUEST, []);
                clockSync.LastRequestAt = now;
                if (poll.IsSuccess && boardState.Communicator.Send(poll.Value))
                    clockSync.RequestSentAt = HostClock.NowSeconds;
                continue;
            }

            if (boardState.HeartbeatArmed && now - boardState.LastHeardAt > Constants.BOARD_LOST_AFTER_SECONDS)
            {
                BoardLost(machineIo, boardState, $"nothing received for {now - boardState.LastHeardAt:0.#} s");
                continue;
            }

            if (clockSync.RequestSentAt is double sentAt)
            {
                if (now - sentAt < CLOCK_SYNC_RESPONSE_TIMEOUT_SECONDS)
                    continue;
                clockSync.RequestSentAt = null;
            }

            if (now - clockSync.LastRequestAt < GetClockSyncInterval(clockSync))
                continue;

            Board? board = FindBoard(machineIo.Machine.CurrentState, boardState.Communicator.Id);
            if (board is null)
                continue;

            clockSync.NominalFrequencyHz = board.ClockFrequency.Hertz;

            Result<DataPacket> request = DataPacket.New(boardState.Communicator.Id, 0, CommandCode.CLOCK_SYNC_REQUEST, []);
            Debug.Assert(request.IsSuccess);

            clockSync.LastRequestAt = now;
            double sendTime = HostClock.NowSeconds;
            if (boardState.Communicator.Send(request.Value))
                clockSync.RequestSentAt = sendTime;
            else
                BoardLost(machineIo, boardState, "a clock sync request couldn't be sent");
        }
    }

    /// <summary>
    /// Returns the board that uses the given communicator, or null if no such board has been added to the machine.
    /// </summary>
    /// <param name="machine">Machine whose boards are searched.</param>
    /// <param name="communicatorId">Id of the communicator to find the board of.</param>
    /// <returns>The board, or null if none uses the communicator.</returns>
    private static Board? FindBoard(MachineStatePredicted machine, uint communicatorId) =>
        machine.Entities.Boards.Values.FirstOrDefault(board => board.CommunicatorId == communicatorId);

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
        if (!ReferenceEquals(machineIo.WatchdogFront.Command, front) || !front.AllPacketsSent)
        {
            machineIo.WatchdogFront = (front, now);
            return;
        }

        double allowedSeconds = GetAllowedSeconds(front);
        if (now - machineIo.WatchdogFront.Since > allowedSeconds)
            Fault(machineIo, front.QueuedCommand, FaultType.WatchdogTimeout, $"no response from the board within {allowedSeconds:0.#} s");
    }

    /// <summary>
    /// Sends <see cref="DataPacket"/>s of the commands in <see cref="MachineIo.ReadyToSend"/> via their
    /// <see cref="ICommunicator"/>s and tracks them in <see cref="MachineIo.InFlight"/>.
    /// Sends until either an error is encountered, a board's command buffer doesn't have enough space for the next
    /// data packet, or a board has 256 packets in flight (all sequence numbers in use). The board's
    /// <see cref="CommandCode.BUFFER_BYTES_FREED"/> and completion messages wake the I/O thread to continue.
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

            // Commands with no data to send don't need a board.
            if (nextCommand.DataPackets.Count <= 0)
            {
                machineIo.ReadyToSend.Dequeue();

                if (machineIo.InFlight.Count <= 0)
                {
                    // Just apply the resultant machine if there are no commands in front of the current one.
                    machineIo.CountResolved(nextCommand);
                    machineIo.Machine.CurrentState = nextCommand.ResultantMachine;
                    machineIo.PublishEvent(new CommandResolvedEvent(nextCommand));
                }
                else
                {
                    // We can't apply the resultant machine until the earlier sent commands are completed.
                    machineIo.InFlight.Add(new InFlightCommand(nextCommand) { AllPacketsSent = true });
                }

                continue;
            }

            if (machineIo.CommandBeingSent is null && !StartSendingCommand(machineIo, nextCommand))
                return;

            InFlightCommand commandBeingSent = machineIo.CommandBeingSent!;

            while (machineIo.DataPacketsReadyToSend.Count > 0)
            {
                DataPacket dataPacket = machineIo.DataPacketsReadyToSend.Peek();
                BoardState boardState = machineIo.BoardStates[dataPacket.CommunicatorId];
                ICommunicator communicator = boardState.Communicator;
                uint dataPacketSize = (uint)dataPacket.TotalLength;

                // No more room in the microcontroller's buffer, try again once it frees some.
                if (boardState.BufferBytesFree < dataPacketSize)
                    return;

                // Every sequence number is in use on this board, wait for a completion.
                byte sequenceNumber = boardState.PeekNextSequenceNumber();
                if (boardState.InFlightBySequenceNumber.ContainsKey(sequenceNumber))
                    return;

                // Only assign the sequence number right before sending data packet because if a
                // command is cancelled, we don't want to increment the sequence number.
                sequenceNumber = boardState.TakeNextSequenceNumber();
                DataPacket dataPacketWithSequenceNum = dataPacket.SetSequenceNumber(sequenceNumber);

                // Track the packet before sending so its completion is recognized.
                boardState.InFlightBySequenceNumber[sequenceNumber] = commandBeingSent;
                commandBeingSent.PendingPackets.Add((communicator.Id, sequenceNumber));
                boardState.OccupyBufferBytes(dataPacketSize);

                if (!communicator.Send(dataPacketWithSequenceNum))
                {
                    boardState.InFlightBySequenceNumber.Remove(sequenceNumber);
                    commandBeingSent.PendingPackets.Remove((communicator.Id, sequenceNumber));
                    boardState.FreeBufferBytes(dataPacketSize);

                    string message = $"Failed to send data packet using communicator '{communicator.Name}'";

                    // If no board has received any of this command, the commands before it can still finish.
                    // Otherwise some boards would run part of it, so every board is stopped.
                    if (commandBeingSent.PendingPackets.Count <= 0 && commandBeingSent.CompletedPacketCount <= 0)
                        StopBeforeCommand(machineIo, nextCommand, FaultType.CommunicationFailed, message);
                    else
                        FaultPartlySentCommand(machineIo, nextCommand, message);
                    BoardLost(machineIo, boardState, message);
                    return;
                }

                machineIo.DataPacketsReadyToSend.Dequeue();
            }

            // Every data packet of the command has been sent.
            commandBeingSent.AllPacketsSent = true;
            machineIo.ReadyToSend.Dequeue();
            machineIo.CommandBeingSent = null;
            machineIo.PublishEvent(new CommandSentEvent(nextCommand));

            // Resolve in case the board already reported every packet complete.
            ResolveCompletedCommands(machineIo);
        }
    }

    /// <summary>
    /// Starts sending the front command of <see cref="MachineIo.ReadyToSend"/>: decides when each board should start
    /// it, adds the timing headers and fills <see cref="MachineIo.DataPacketsReadyToSend"/>.
    /// Returns false (and stops sending) if the command can't be sent.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="queuedCommand">The front command of <see cref="MachineIo.ReadyToSend"/>.</param>
    /// <returns>True if the command can be sent, false if sending was stopped.</returns>
    private bool StartSendingCommand(MachineIo machineIo, QueuedCommand queuedCommand)
    {
        uint? missingCommunicatorId = queuedCommand.DataPackets
            .Select(dataPacket => (uint?)dataPacket.CommunicatorId)
            .FirstOrDefault(id => !machineIo.BoardStates.ContainsKey(id!.Value));
        if (missingCommunicatorId is not null)
        {
            StopBeforeCommand(machineIo, queuedCommand, FaultType.CommandInvalid, $"Communicator {missingCommunicatorId} doesn't exist");
            return false;
        }

        IReadOnlyDictionary<uint, CommandTiming> timings = ScheduleCommand(machineIo, queuedCommand);

        List<DataPacket> dataPacketsWithTiming = [];
        foreach (DataPacket dataPacket in queuedCommand.DataPackets)
        {
            Result<DataPacket> withTiming = dataPacket.WithTiming(timings[dataPacket.CommunicatorId]);
            if (withTiming.IsError)
            {
                // ScheduleCommand already counted this command in the boards' schedules. Nothing more is sent
                // until faults are cleared, which resets the schedules.
                StopBeforeCommand(machineIo, queuedCommand, FaultType.CommandInvalid, withTiming.Exception.Message);
                return false;
            }
            dataPacketsWithTiming.Add(withTiming.Value);
        }

        foreach (DataPacket dataPacket in dataPacketsWithTiming)
            machineIo.DataPacketsReadyToSend.Enqueue(dataPacket);

        InFlightCommand inFlightCommand = new(queuedCommand);
        machineIo.InFlight.Add(inFlightCommand);
        machineIo.CommandBeingSent = inFlightCommand;
        return true;
    }

    /// <summary>
    /// Decides when each board should start a command.
    /// If every board involved has a synchronized clock and no unresolved conditional command, all of them get the
    /// same start time (as each board's own clock ticks), right after the latest of their previously scheduled commands.
    /// Otherwise each board is told to start right after its previous command.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="queuedCommand">The command being scheduled.</param>
    /// <returns>The timing header for each communicator the command is sent to, keyed by communicator id.</returns>
    private static IReadOnlyDictionary<uint, CommandTiming> ScheduleCommand(MachineIo machineIo, QueuedCommand queuedCommand)
    {
        double now = HostClock.NowSeconds;
        double durationSeconds = Math.Max(0, queuedCommand.ExpectedDuration.Seconds);
        List<BoardState> boardStates = [.. queuedCommand.DataPackets
            .Select(dataPacket => dataPacket.CommunicatorId)
            .Distinct()
            .Select(id => machineIo.BoardStates[id])];

        Dictionary<uint, CommandTiming> timings = [];
        bool canUseClock = boardStates.All(state => state.ClockSync.IsSynced && state.UnresolvedConditionalCount <= 0);

        if (canUseClock)
        {
            double start = Math.Max(now + SCHEDULE_LEAD_SECONDS, boardStates.Max(state => state.ScheduledEndHostSeconds));
            foreach (BoardState state in boardStates)
            {
                timings[state.Communicator.Id] = CommandTiming.AtClock(state.ClockSync.HostToBoardTicks(start));
                state.ScheduledEndHostSeconds = start + durationSeconds;
            }
        }
        else
        {
            foreach (BoardState state in boardStates)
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
            foreach (BoardState state in boardStates)
                state.UnresolvedConditionalCount++;

        return timings;
    }

    /// <summary>
    /// Validates an immediate command against the machine's status, sends its data packets and applies its host action.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="command">The immediate command.</param>
    /// <param name="dataPackets">Its data packets.</param>
    /// <returns><see cref="Result.Success"/> if it was sent, otherwise the error.</returns>
    private Result SendImmediate(MachineIo machineIo, IImmediateCommand command, IEnumerable<DataPacket> dataPackets)
    {
        Result result = ValidateHostAction(machineIo, command);
        if (result.IsError)
            return result;

        List<string> failures = SendImmediateDataPackets(machineIo, dataPackets);
        if (failures.Count > 0)
        {
            result = new Exception($"'{command.Description}' could not be sent to: {string.Join(", ", failures)}.");

            // A pause still applies on the host so nothing more is sent. The boards that didn't receive it
            // never confirm, so the pause times out and stops the machine.
            if (command.HostAction != ImmediateHostAction.Pause)
                return result;
        }

        ApplyHostAction(machineIo, command);
        machineIo.Machine.CurrentState.ResultMessageLogger.Log($"Immediate command sent: {command.Description}.");
        return result;
    }

    /// <summary>
    /// Checks that an immediate command's host action makes sense in the machine's current status,
    /// for example that only a paused machine is resumed, and that an automatic
    /// <see cref="ClearFaultsCommand"/> only clears faults the <see cref="MachineStatePredicted.FaultPolicy"/> allows.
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
            string? lost = machineIo.BoardStates.Values.Where(boardState => boardState.IsLost)
                .Select(boardState => $"'{boardState.Communicator.Name}'").FirstOrDefault();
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

        if (command is ClearFaultsCommand { Automatic: true })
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
    /// Performs an immediate command's <see cref="IImmediateCommand.HostAction"/> on the host after its data packets were sent.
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
                machineIo.BoardsYetToPause.UnionWith(machineIo.BoardStates.Keys);
                if (machineIo.BoardsYetToPause.Count <= 0)
                    FinishPause(machineIo);
                break;

            case ImmediateHostAction.Resume:
                SetStatus(machineIo, MachineQueueStatus.Running, MachineQueueStatus.Running);
                planner?.Post(new ResumePlanningMessage(machineIo.Id));
                break;

            case ImmediateHostAction.ClearFaults:
                // The boards clear their command buffers when they clear faults.
                foreach (BoardState boardState in machineIo.BoardStates.Values)
                    boardState.ResetQueue(now);
                machineIo.SetTimeScale(1.0);
                machineIo.Machine.Faults.Clear([.. machineIo.Machine.Faults.Active.Keys]);
                SetStatus(machineIo, MachineQueueStatus.Running, MachineQueueStatus.Running);

                // Plan from the confirmed state, which may differ from the prediction the planner stopped at (for
                // example after a conditional command). Commands enqueued while faulted are kept.
                planner?.Post(new ResetToMessage(
                    machineIo.Id, machineIo.Machine.CurrentState, machineIo.Generation, [], machineIo.LastAcceptedBatchId));
                planner?.Post(new ResumePlanningMessage(machineIo.Id));
                break;

            case ImmediateHostAction.SetSpeedFactor when command is SetSpeedFactorCommand setSpeedFactor:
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
    /// Every other unsent command, and everything the <see cref="Planner"/> holds, is planned again at S, behind a
    /// <see cref="RestoreTimeScaleCommand"/> that returns k to 1 where the first replanned command starts.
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

        // Unsent commands starting within the frozen window are kept; the rest are planned again. Old restores are
        // dropped wherever they are, since a new one follows the frozen moves if they are slowed.
        QueuedCommand? beingSent = machineIo.CommandBeingSent?.QueuedCommand;
        List<QueuedCommand> kept = [];
        List<ICommand> toReplan = [];
        foreach (QueuedCommand queuedCommand in machineIo.ReadyToSend)
        {
            if (ReferenceEquals(queuedCommand, beingSent))
                continue;
            if (toReplan.Count > 0 || startsIn >= Constants.FROZEN_WINDOW_SECONDS)
                toReplan.Add(queuedCommand.Command);
            else if (queuedCommand.Command is not RestoreTimeScaleCommand)
            {
                kept.Add(queuedCommand);
                startsIn += Math.Max(0, queuedCommand.RunTimeEstimate.Seconds);
                highestPlannedFactor = Math.Max(highestPlannedFactor, queuedCommand.PlannedSpeedFactor ?? 0);
            }
        }
        toReplan.RemoveAll(command => command is RestoreTimeScaleCommand);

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
            queuedCommand.Command is IConditionalCommand { IsResultPredictable: false });

        planner?.Post(new ResetToMessage(
            machineIo.Id,
            planFrom,
            machineIo.Generation,
            toReplan,
            machineIo.LastAcceptedBatchId,
            IsReplan: true,
            Barrier: barrier,
            RestoreTimeScale: timeScale < 1.0));
    }

    /// <summary>
    /// Reads the restart id and communication-timeout flag a board may add to its
    /// <see cref="CommandCode.CLOCK_SYNC_RESPONSE"/>. A board that rebooted or whose timeout fired lost its
    /// configuration or shut down, so the machine must be rebuilt: the board is treated as lost and then reconnected.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardState">The board.</param>
    /// <param name="payload">The response's payload.</param>
    /// <param name="dataPacketSource">Description of the board, for the log.</param>
    /// <returns>True if the response must not be used as a clock sample.</returns>
    private bool CheckRestart(MachineIo machineIo, BoardState boardState, ReadOnlySpan<byte> payload, string dataPacketSource)
    {
        const int RESTART_INFO_END = sizeof(ulong) + sizeof(uint) + 1;
        if (payload.Length < RESTART_INFO_END)
            return false;

        uint restartId = BitConverter.ToUInt32(payload[sizeof(ulong)..(sizeof(ulong) + sizeof(uint))]);
        bool timeoutFired = (payload[sizeof(ulong) + sizeof(uint)] & 1) != 0;
        bool rebooted = boardState.RestartId is uint knownId && knownId != restartId;
        boardState.RestartId = restartId;

        // A rebuild resets every board, so whatever they report meanwhile is the new starting point.
        if (rebooted)
            boardState.ClockSync = new ClockSync();
        if (machineIo.Reinitializing)
            return rebooted;
        if (!rebooted && (!timeoutFired || machineIo.NeedsReinitialization))
            return false;

        machineIo.NeedsReinitialization = true;
        string reason = rebooted ? "the board restarted" : "the board's communication timeout fired and it shut down";
        if (!boardState.IsLost)
            BoardLost(machineIo, boardState, reason);
        else
            machineIo.Machine.CurrentState.ResultMessageLogger.Log($"{dataPacketSource}: {reason}, so the machine must be rebuilt.");
        Reconnected(machineIo, boardState, dataPacketSource);
        return true;
    }

    /// <summary>
    /// Marks a board as lost: its machine stops (<see cref="FaultType.CommunicationFailed"/>), the machine's other boards
    /// keep their heaters and positions for <see cref="Constants.COMMUNICATION_HOLD_SECONDS"/>, and the board is polled
    /// every <see cref="Constants.LOST_BOARD_POLL_SECONDS"/>. It keeps its communicator id.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardState">The lost board.</param>
    /// <param name="reason">How the loss was noticed, for the log.</param>
    private void BoardLost(MachineIo machineIo, BoardState boardState, string reason)
    {
        if (boardState.IsLost)
            return;

        double now = HostClock.NowSeconds;
        boardState.LostSince = now;
        boardState.LastPolledAt = now;
        boardState.ClockSync.RequestSentAt = null;
        boardState.PositionsUncertain = machineIo.InFlight.Count > 0;
        if (machineIo.Reinitializing)
            machineIo.NeedsReinitialization = true;

        string message = $"lost communication with '{boardState.Communicator.Name}' ({reason})";
        if (machineIo.SendStatus is MachineQueueStatus.Running or MachineQueueStatus.Pausing or MachineQueueStatus.Paused)
            Fault(machineIo, null, FaultType.CommunicationFailed, message);
        else
            LatchFault(machineIo, FaultType.CommunicationFailed, message);

        machineIo.Machine.CurrentState.ResultMessageLogger.Log(
            $"The other boards keep their heaters and positions for {Constants.COMMUNICATION_HOLD_SECONDS / 60:0.#} min " +
            $"while '{boardState.Communicator.Name}' is polled every {Constants.LOST_BOARD_POLL_SECONDS:0.#} s.");
    }

    /// <summary>
    /// A lost board answered. Whatever it still had queued is discarded (<see cref="CommandCode.PAUSE"/>). Once every
    /// board is back, the machine is rebuilt if it must be, and otherwise waits for faults to be cleared.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="boardState">The board that answered.</param>
    /// <param name="dataPacketSource">Description of the board, for the log.</param>
    private void Reconnected(MachineIo machineIo, BoardState boardState, string dataPacketSource)
    {
        double now = HostClock.NowSeconds;
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        boardState.LostSince = double.NaN;
        boardState.LastHeardAt = now;

        Result<DataPacket> pause = DataPacket.New(boardState.Communicator.Id, 0, CommandCode.PAUSE, []);
        if (pause.IsSuccess)
            boardState.Communicator.Send(pause.Value);
        boardState.ResetQueue(now);
        logger.Log($"Reconnected to {dataPacketSource}.");

        if (machineIo.HoldExpired)
            machineIo.NeedsReinitialization = true;

        // The board may have run commands the host discarded when it was lost.
        if (boardState.PositionsUncertain && !machineIo.NeedsReinitialization)
        {
            machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithAllAxesUnhomed();
            LatchFault(machineIo, FaultType.PositionLost,
                $"Commands were running when '{boardState.Communicator.Name}' was lost, so it may have moved on its own");
            logger.Log("Commands were running when the board was lost, so all axes must be homed again.");
        }
        boardState.PositionsUncertain = false;

        if (machineIo.BoardStates.Values.Any(other => other.IsLost))
        {
            logger.Log("Waiting for the machine's other lost boards.");
            return;
        }

        if (machineIo.NeedsReinitialization)
            StartReinitialization(machineIo, null);
        else
            logger.Log("Every board is connected again. Clear faults to continue.");
    }

    /// <summary>
    /// Once a board has been lost for <see cref="Constants.COMMUNICATION_HOLD_SECONDS"/>, turns the machine's other boards
    /// off (heaters and motors, with an emergency stop), like the lost board does on its side. The machine is rebuilt
    /// when the board returns.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    private static void CheckCommunicationHold(MachineIo machineIo)
    {
        double lostSince = machineIo.LostSince;
        if (double.IsNaN(lostSince) || machineIo.HoldExpired ||
            HostClock.NowSeconds - lostSince < Constants.COMMUNICATION_HOLD_SECONDS)
            return;

        machineIo.HoldExpired = true;
        machineIo.NeedsReinitialization = true;
        foreach (BoardState boardState in machineIo.BoardStates.Values.Where(boardState => !boardState.IsLost))
        {
            Result<DataPacket> stop = DataPacket.New(boardState.Communicator.Id, 0, CommandCode.EMERGENCY_STOP, []);
            if (stop.IsSuccess)
                boardState.Communicator.Send(stop.Value);
        }
        machineIo.Machine.CurrentState = machineIo.Machine.CurrentState.WithAllAxesUnhomed();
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
        string? lost = machineIo.BoardStates.Values.Where(boardState => boardState.IsLost)
            .Select(boardState => $"'{boardState.Communicator.Name}'").FirstOrDefault();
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
        foreach (BoardState boardState in machineIo.BoardStates.Values)
        {
            boardState.RestartId = null;
            boardState.ClockSync = new ClockSync();
            boardState.HeartbeatArmed = false;
            boardState.LastHeardAt = now;
        }
        machineIo.DiscardUnresolvedCommands(now);

        MachineStatePredicted old = machineIo.Machine.CurrentState;
        MachineStatePredicted empty = new(old.Name, old.DisplayUnits, old.ResultMessageLogger, old.MotionSystem.Precisions)
        {
            Triggers = old.Triggers,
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
        if (machineIo.NeedsReinitialization && !machineIo.BoardStates.Values.Any(boardState => boardState.IsLost))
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
    /// start as soon as the packet arrives.</param>
    private static void SendTimeScale(MachineIo machineIo, double timeScale, double atHostSeconds)
    {
        IResultMessageLogger logger = machineIo.Machine.CurrentState.ResultMessageLogger;
        List<DataPacket> dataPackets = [];
        foreach (Board board in machineIo.Machine.CurrentState.Entities.Boards.Values.DistinctBy(board => board.CommunicatorId))
        {
            ulong atTick = machineIo.BoardStates.TryGetValue(board.CommunicatorId, out BoardState? boardState) &&
                boardState.ClockSync.IsSynced
                ? boardState.ClockSync.HostToBoardTicks(atHostSeconds)
                : 0;
            Result<DataPacket> dataPacket = SetSpeedFactorCommand.CreateTimeScalePacket(
                board, CommandCode.SET_TIME_SCALE_NOW, timeScale, atTick);
            if (dataPacket.IsError)
                logger.Log($"Warning: couldn't create the time scale packet for board '{board.Name}': {dataPacket.Exception.Message}");
            else
                dataPackets.Add(dataPacket.Value);
        }

        List<string> failures = SendImmediateDataPackets(machineIo, dataPackets);
        if (failures.Count > 0)
            logger.Log($"Warning: the new speed couldn't be sent to: {string.Join(", ", failures)}. Moves already sent run at their old speed.");
    }
}
