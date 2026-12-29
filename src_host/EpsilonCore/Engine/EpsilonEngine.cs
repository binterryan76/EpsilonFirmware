using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Scripting;
using EpsilonCore.Communication;
using EpsilonCore.Display;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;

namespace EpsilonCore.Engine;

/// <summary>
/// The entry point for running machines. It is a thin facade over two owners that each run on their own thread and
/// talk only through message inboxes, so no state is shared under a lock:
/// <list type="bullet">
/// <item><see cref="Planner"/>: validates each queued command against <see cref="Machine.LatestQueuedState"/>,
/// solves moves and hands the planned commands to the <see cref="IoManager"/>. It owns every <see cref="MachinePlan"/>.</item>
/// <item><see cref="IoManager"/>: sends planned commands as the boards' buffers allow, processes received messages,
/// resolves completed commands, keeps board clocks synchronized, runs the watchdogs and applies immediate commands,
/// pauses and faults. It owns every <see cref="MachineIo"/>.</item>
/// </list>
/// Start by adding a machine with <see cref="AddMachineQueue"/>, which starts both threads.
///
/// Commands run in one of three ways:
/// <list type="bullet">
/// <item><b>Scheduled</b> (<see cref="IScheduledCommand"/>, and plain <see cref="ICommand"/>s): queued with
/// <see cref="EnqueueCommand(uint, ICommand)"/>, run in order at a known time. Their resultant machine is predicted when they are planned.
/// Once the board clocks are synchronized, each one is given the exact board clock tick to start at
/// (see <see cref="CommandTiming"/>), which keeps several boards in step.</item>
/// <item><b>Conditional</b> (<see cref="IConditionalCommand"/>): queued and run in order, but finish at an unknown time
/// because they wait for a sensor. The board reports a <see cref="CommandOutcome"/> and the command's
/// <see cref="IConditionalCommand.Resolve"/> builds the real resultant machine. If the result can't be predicted,
/// planning stops at the command (a barrier) until it resolves.</item>
/// <item><b>Immediate</b> (<see cref="IImmediateCommand"/>): sent with <see cref="SendImmediate"/> or
/// <see cref="SendImmediateAsync"/>, skipping every queue and the board's command buffer. Used for emergency stop,
/// pause, resume, babystep and status queries. An emergency stop is sent straight from the caller's thread.</item>
/// </list>
///
/// Each command can contain several messages, each for a different microcontroller. Every board numbers the queued
/// messages it receives, and the host counts them the same way, so completions are matched to the right command even
/// when several boards finish out of order. Each board's <see cref="LinkWindow"/> makes sure every frame arrives once
/// and in order.
/// A command only resolves once all of its messages have completed and every command before it has resolved,
/// so <see cref="Machine.CurrentState"/> always advances in queue order.
/// Space in the boards' command buffers is tracked from the cumulative <see cref="CommandCode.PROGRESS"/> messages.
///
/// Dispose the engine to shut every machine down safely and disconnect the boards.
///
/// See the "Communication Protocol" page of the Obsidian documentation for the protocol the boards must implement,
/// and the "Engine Threading" architecture decision for the threading design.
/// </summary>
public sealed class EpsilonEngine : IDisposable
{
    private readonly IoManager ioManager;
    private readonly Planner planner;
    private readonly ConcurrentDictionary<uint, MachineIo> machines = [];
    private readonly Lock addMachineLock = new();
    private readonly Lock startLock = new();

    /// <summary>
    /// Runs every machine's triggers on a dedicated thread.
    /// </summary>
    private readonly TriggerDispatcher triggerDispatcher = new();

    private volatile bool started;
    private volatile bool disposed;
    private volatile IScriptRunner? scriptRunner;

    /// <summary>
    /// Raised when <see cref="AddMachineQueue"/> adds a machine, on the thread that added it and before any command
    /// can be queued to it, so handlers can queue trigger commands that run before anything else.
    /// This is the only public engine event: everything that happens to a machine is observed through triggers
    /// (see <see cref="Machines.Triggers.Trigger"/>), because a notification that a machine exists can't belong to a machine.
    /// The sender object will be this <see cref="EpsilonEngine"/>.
    /// </summary>
    public EventHandler<Machine>? MachineAdded;

    /// <summary>
    /// Indicates if the engine's threads are running.
    /// False until the first machine is added, and again once the engine is disposed.
    /// </summary>
    public bool Running => started && !disposed;

    /// <summary>
    /// Logger to use for errors that occur not related to a specific machine.
    /// </summary>
    public IResultMessageLogger EngineLogger { get; }

    /// <summary>
    /// Creates the engine. Its threads start when the first machine is added.
    /// </summary>
    /// <param name="logger">Logger for errors not related to a specific machine.</param>
    /// <param name="options">Thread settings, or null for <see cref="EngineOptions.Default"/>.</param>
    /// <exception cref="InvalidOperationException">The embedded message schema (<c>protocol.def</c>) is missing or
    /// malformed (see <see cref="CommunicationSchema.Load"/>).</exception>
    public EpsilonEngine(IResultMessageLogger logger, EngineOptions? options = null)
    {
        Result schema = CommunicationSchema.Load();
        if (schema.IsError)
            throw new InvalidOperationException($"The message schema didn't load: {schema.Exception!.Message}", schema.Exception);

        EngineLogger = logger;
        Options = options ?? EngineOptions.Default;
        ioManager = new IoManager(logger);
        planner = new Planner(ioManager, Options.EffectivePlannerWorkerCount, () => scriptRunner);
    }

    /// <summary>
    /// Runs the scripts machines call with <see cref="Commands.ScriptCommands.RunScriptCommand"/> (EpsilonScripting's
    /// <c>ScriptRunner</c>), or null. Set it before adding machines: every machine added while it is set gets its
    /// <see cref="IScriptRunner.SupportedScripts"/> registered first. Without one, script calls fail with
    /// <see cref="Machines.Faults.FaultType.ScriptFailed"/>.
    /// </summary>
    public IScriptRunner? ScriptRunner
    {
        get => scriptRunner;
        set => scriptRunner = value;
    }

    /// <summary>
    /// The thread settings the engine was created with.
    /// </summary>
    public EngineOptions Options { get; }

    /// <summary>
    /// Adds a machine and starts the engine's threads if they aren't running.
    /// There is exactly one queue per machine.
    /// Raises <see cref="MachineAdded"/> before returning, so its handlers can queue commands that run first.
    /// </summary>
    /// <param name="machine">The machine to add. Its <see cref="Machine.Id"/> is set to the new id.</param>
    /// <param name="initialize">The machine's initialization routine: enqueues the setup commands (boards, pins, axes,
    /// kinematics, ...) on the given engine and machine id, and returns once they complete. The engine doesn't run it
    /// now; the caller usually awaits it once after adding the machine. The engine runs it again to rebuild the machine
    /// from an empty state after a communication fault that needs it (a board rebooted or was lost for too long), and
    /// for <see cref="ReinitializeAsync"/>. Null if the machine can't be rebuilt automatically.</param>
    /// <exception cref="ObjectDisposedException">Thrown if the engine has been disposed.</exception>
    public void AddMachineQueue(Machine machine, Func<EpsilonEngine, uint, Task<Result>>? initialize = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        IResultMessageLogger machineLogger = machine.CurrentState.ResultMessageLogger;
        MachineIo machineIo;
        lock (addMachineLock)
        {
            if (machines.Values.Any(io => ReferenceEquals(io.Machine, machine)))
            {
                machineLogger.Log($"Machine '{machine.Name}' was not added because it has already been added.");
                return;
            }

            uint id = machines.NextId();
            machine.Id = id;
            machineIo = new MachineIo(machine)
            {
                Id = id,
                Initialize = initialize is null ? null : () => initialize(this, id),
            };
            machines[id] = machineIo;
        }

        StartIfNeeded();
        triggerDispatcher.AddMachine(machine);

        // Both inboxes are first in, first out, so each owner knows the machine before any of its commands arrive.
        ioManager.Post(new AddMachineIoMessage(machineIo));
        planner.Post(new AddMachinePlanMessage(machineIo));

        // The supported scripts are registered before anything else; a machine overrides one by adding its own.
        if (scriptRunner is IScriptRunner runner && runner.SupportedScripts.Count > 0)
            planner.Post(new CommandsEnqueuedMessage(machineIo.Id,
                [.. runner.SupportedScripts.Select(script => new Commands.ScriptCommands.AddScriptCommand(script).AsUnbound())]));

        machineLogger.Log($"New machine added: '{machine.Name}'.");
        MachineAdded?.Invoke(this, machine);
    }

    /// <summary>
    /// Starts the <see cref="Planner"/> and <see cref="IoManager"/> threads the first time a machine is added.
    /// </summary>
    private void StartIfNeeded()
    {
        lock (startLock)
        {
            if (started)
                return;
            started = true;
            ioManager.Start(planner, Options.PinIoThread);
            planner.Start();
        }
    }

    /// <summary>
    /// Connects a machine to a board and identifies it: <see cref="Connect"/> on a pool thread (finding a USB device can
    /// take a while), then <see cref="IdentifyBoardAsync"/>. Then enqueue an
    /// <see cref="Commands.SetupCommands.AddCommunicatorDefinitionCommand"/> with the same definition, so the machine
    /// records how to reach the board, and an <see cref="Commands.SetupCommands.AddBoardCommand"/> whose
    /// <see cref="Board"/> has the identity and the definition's id. An initialization routine calls it for each board:
    /// run again for a rebuild, a definition already connected keeps its communicator.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="definition">How to reach the board; its id must not be used by a different definition on this
    /// machine.</param>
    /// <returns>The board's identity, or why it couldn't be reached or identified.</returns>
    public async Task<Result<BoardIdentity>> ConnectBoardAsync(uint machineId, CommunicatorDefinition definition)
    {
        Result connected = await Task.Run(() => Connect(machineId, definition)).ConfigureAwait(false);
        if (connected.IsError)
            return connected.Exception;
        return await IdentifyBoardAsync(machineId, definition.Id).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects a machine to a board: makes the communicator from its definition
    /// (<see cref="CommunicatorDefinition.CreateCommunicator"/>), starts tracking the board, opens it and sends
    /// <c>RESET</c> and <c>IDENTIFY</c>. Communicators are kept by the engine, not in the immutable
    /// <see cref="MachineStatePredicted"/>, because they are mutable. A definition already connected keeps its
    /// communicator, and a detached board (<see cref="Commands.SetupCommands.SetEntitiesActiveCommand"/>) is left
    /// detached, so an initialization routine run for a rebuild can add it again while it is unplugged. Blocks while the
    /// board is found; <see cref="ConnectBoardAsync"/> doesn't.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="definition">How to reach the board; its id must not be used by a different definition on this
    /// machine.</param>
    /// <returns><see cref="Result.Success"/> if it is connected, otherwise why not.</returns>
    public Result Connect(uint machineId, CommunicatorDefinition definition)
    {
        if (definition.Value is null)
            return new ArgumentException("The communicator definition is empty.");
        if (!machines.TryGetValue(machineId, out MachineIo? machineIo))
            return new ArgumentException($"Communicator '{definition.Name}' could not be added because machine {machineId} doesn't exist.");

        // A detached board is reattached by the SetEntitiesActiveCommand that reactivates it, not here.
        if (machineIo.DetachedIdentities.ContainsKey(definition.Id))
            return Result.Success;
        lock (machineIo.Communicators)
        {
            if (machineIo.CommunicatorDefinitions.TryGetValue(definition.Id, out CommunicatorDefinition existing))
                return existing.Equals(definition)
                    ? Result.Success
                    : new ArgumentException($"Communicator {definition.Id} of machine {machineId} is already '{existing.Name}', connected another way.");
        }
        Result<ICommunicator> created = definition.CreateCommunicator();
        if (created.IsError)
            return created.Exception;
        return AddCommunicator(machineIo, definition, created.Value!);
    }

    /// <summary>
    /// Adds a communicator made from a definition to a machine and opens it: the board's bookkeeping first, then the
    /// receive handler, which posts each frame to the <see cref="IoManager"/>'s inbox.
    /// </summary>
    /// <param name="machineIo">The machine.</param>
    /// <param name="definition">The definition it was made from; its id becomes the communicator's.</param>
    /// <param name="communicator">The communicator, not yet open.</param>
    /// <returns><see cref="Result.Success"/> if it was added and opened, otherwise the error.</returns>
    private Result AddCommunicator(MachineIo machineIo, CommunicatorDefinition definition, ICommunicator communicator)
    {
        lock (machineIo.Communicators)
        {
            if (machineIo.Communicators.ContainsKey(definition.Id))
                return new ArgumentException($"Communicator {definition.Id} of machine {machineIo.Id} was connected at the same time.");
            communicator.Id = definition.Id;
            communicator.MachineId = machineIo.Id;
            machineIo.Communicators[definition.Id] = communicator;
            machineIo.CommunicatorDefinitions[definition.Id] = definition;
        }

        // The board's bookkeeping exists before any packet from it can arrive, because both go through the same inbox.
        ioManager.Post(new AddBoardMessage(machineIo.Id, communicator));

        ioManager.Subscribe(machineIo, communicator);

        return communicator.Connect() ? Result.Success : new IOException($"Could not connect to communicator '{communicator.Name}'.");
    }

    /// <summary>
    /// Adds a command to the machine's queue to be planned and sent.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="command">The command to queue.</param>
    public void EnqueueCommand(uint machineId, ICommand command) =>
        EnqueueCommands(machineId, [command.AsUnbound()]);

    /// <summary>
    /// Adds an unbound command (such as one from G-code) to the machine's queue, to be bound to the machine just before
    /// it is planned, then planned and sent.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="command">The command to queue.</param>
    public void EnqueueCommand(uint machineId, IUnboundCommand command) =>
        EnqueueCommands(machineId, [command]);

    /// <summary>
    /// Adds commands to the machine's queue to be planned and sent, in order.
    /// Ignored if the machine doesn't exist.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="commands">The commands to queue, in order.</param>
    public void EnqueueCommands(uint machineId, IEnumerable<ICommand> commands) =>
        EnqueueCommands(machineId, commands.AsUnbound());

    /// <summary>
    /// Adds unbound commands (such as a G-code program) to the machine's queue, in order: each is bound to the machine
    /// the commands before it leave just before it is planned (see <see cref="IUnboundCommand.Bind"/>). A command that
    /// can't be bound is invalid, like any invalid command. Ignored if the machine doesn't exist.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="commands">The commands to queue, in order.</param>
    public void EnqueueCommands(uint machineId, IEnumerable<IUnboundCommand> commands)
    {
        if (!machines.ContainsKey(machineId))
            return;

        planner.Post(new CommandsEnqueuedMessage(machineId, [.. commands]));
    }

    /// <summary>
    /// Returns a task that completes once every command enqueued to the machine before this call has been planned,
    /// sent and resolved.
    /// The result is an error if the machine doesn't exist, or if it is paused, faults or is emergency stopped first.
    /// Await it rather than blocking on it from a UI thread.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns>A task completing with <see cref="Result.Success"/> once every command resolved, otherwise the reason they didn't.</returns>
    public Task<Result> WhenAllCommandsComplete(uint machineId)
    {
        if (!machines.ContainsKey(machineId))
            return Task.FromResult<Result>(new ArgumentException($"Machine {machineId} doesn't exist."));
        if (!Running)
            return Task.FromResult<Result>(new InvalidOperationException("The engine isn't running."));

        // Continuations run on the thread pool, never on the engine's threads.
        TaskCompletionSource<Result> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        planner.Post(new WaitForCompletionMessage(machineId, completion));
        return completion.Task;
    }

    /// <summary>
    /// Sends an <see cref="EmergencyStopImmediateCommand"/>.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns><see cref="Result.Success"/> if successful, otherwise the error.</returns>
    public Result EmergencyStop(uint machineId) => SendImmediate(machineId, new EmergencyStopImmediateCommand());

    /// <summary>
    /// Sends a <see cref="PauseImmediateCommand"/>.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns><see cref="Result.Success"/> if successful, otherwise the error.</returns>
    public Result Pause(uint machineId) => SendImmediate(machineId, new PauseImmediateCommand());

    /// <summary>
    /// Sends a <see cref="ResumeImmediateCommand"/>.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns><see cref="Result.Success"/> if successful, otherwise the error.</returns>
    public Result Resume(uint machineId) => SendImmediate(machineId, new ResumeImmediateCommand());

    /// <summary>
    /// Sends a <see cref="ClearFaultsImmediateCommand"/>.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns><see cref="Result.Success"/> if successful, otherwise the error.</returns>
    public Result ClearFaults(uint machineId) => SendImmediate(machineId, new ClearFaultsImmediateCommand());

    /// <summary>
    /// Sends an <see cref="IImmediateCommand"/>, skipping every queue, and waits up to
    /// <see cref="Constants.SEND_IMMEDIATE_TIMEOUT_MILLISECONDS"/> for the result.
    /// Use <see cref="SendImmediateAsync"/> from code that can await.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="command">The immediate command to send.</param>
    /// <returns><see cref="Result.Success"/> if successful, otherwise the error.</returns>
    public Result SendImmediate(uint machineId, IImmediateCommand command)
    {
        // The I/O thread handles immediate commands, so waiting for one there would never finish.
        Debug.Assert(!IoManager.IsIoThread, "SendImmediate must not be called on the engine's I/O thread.");
        if (IoManager.IsIoThread)
            return new InvalidOperationException("Immediate commands can't be sent from the engine's I/O thread.");

        Task<Result> task = SendImmediateAsync(machineId, command);
        if (!task.Wait(Constants.SEND_IMMEDIATE_TIMEOUT_MILLISECONDS))
            return new TimeoutException(
                $"'{command.Description}' wasn't handled within {Constants.SEND_IMMEDIATE_TIMEOUT_MILLISECONDS} ms.");
        return task.Result;
    }

    /// <summary>
    /// Sends an <see cref="IImmediateCommand"/>, skipping every queue. The I/O thread validates it against the
    /// machine's status, sends it and applies its host action. An emergency stop is sent from the caller's thread
    /// first so it reaches the boards as fast as possible, then applied on the I/O thread.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="command">The immediate command to send.</param>
    /// <returns>A task completing with <see cref="Result.Success"/> if the command was sent, otherwise the error.</returns>
    public Task<Result> SendImmediateAsync(uint machineId, IImmediateCommand command)
    {
        if (!machines.TryGetValue(machineId, out MachineIo? machineIo))
            return Task.FromResult<Result>(new ArgumentException($"Machine {machineId} doesn't exist."));
        if (!Running)
            return Task.FromResult<Result>(new InvalidOperationException("The engine isn't running."));

        // Triggers are code, so the fault policy decides which faults they may clear.
        if (TriggerDispatcher.IsTriggerThread && command is ClearFaultsImmediateCommand { Automatic: false } clearFaults)
            command = clearFaults with { Automatic = true };

        // The current machine and the communicators are safe to read from any thread.
        ImmediateCommandContext context = new(
            machineIo.Machine.CurrentState,
            [.. machineIo.Communicators.Keys.Order()],
            machineIo.Machine.LiveAdjustments);

        Result<IImmutableList<BoardMessage>> messages = command.CreateMessages(context);
        if (messages.IsError)
            return Task.FromResult<Result>(messages.Exception);

        BoardMessage? invalid = messages.Value.FirstOrDefault(message =>
            message.Definition.Kind != MessageKind.Immediate || message.Bytes.Length > Packing.MAX_MESSAGE_LENGTH);
        if (invalid is not null)
            return Task.FromResult<Result>(new ArgumentException(invalid.Definition.Kind != MessageKind.Immediate
                ? $"'{command.Description}' created a {invalid.Definition.Name} message, which isn't an immediate message."
                : $"'{command.Description}' created a {invalid.Bytes.Length} byte message, more than the {Packing.MAX_MESSAGE_LENGTH} that fit in one frame."));

        TaskCompletionSource<Result> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (command.HostAction == ImmediateHostAction.EmergencyStop)
        {
            // Sent outside the link from this thread so it doesn't wait for the I/O thread; the I/O thread then sends
            // it again through the link, which makes sure it arrives.
            List<string> failures = IoManager.SendUnsequenced(machineIo, messages.Value);
            ioManager.Post(new EmergencyStopSentMessage(machineId, messages.Value, failures, completion));
        }
        else
            ioManager.Post(new SendImmediateMessage(machineId, command, messages.Value, completion));

        return completion.Task;
    }

    /// <summary>
    /// Gets what a board is (its name, clock, command buffer and pins), as the board reports it. Pass it to the
    /// <see cref="Board"/> of an <see cref="Commands.SetupCommands.AddBoardCommand"/>; pins are then added by their names
    /// in it. The engine asks each board when its communicator is added, so this usually answers at once;
    /// <see cref="ConnectBoardAsync"/> calls it. An
    /// initialization routine should call it again, because a board that restarted may have been reflashed.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="communicatorId">Id of the board's communicator (its definition's, from
    /// <see cref="ConnectBoardAsync"/>).</param>
    /// <returns>The identity, or an error if the machine or communicator doesn't exist, the board didn't answer within
    /// <see cref="Constants.IDENTIFY_TIMEOUT_MILLISECONDS"/>, or it doesn't speak this host's protocol (which also
    /// latches <see cref="Machines.Faults.FaultType.ProtocolMismatch"/>).</returns>
    public async Task<Result<BoardIdentity>> IdentifyBoardAsync(uint machineId, uint communicatorId)
    {
        if (!machines.ContainsKey(machineId))
            return new ArgumentException($"Machine {machineId} doesn't exist.");
        if (!Running)
            return new InvalidOperationException("The engine isn't running.");

        TaskCompletionSource<Result<BoardIdentity>> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ioManager.Post(new IdentifyBoardMessage(machineId, communicatorId, completion));
        Task finished = await Task.WhenAny(completion.Task, Task.Delay(Constants.IDENTIFY_TIMEOUT_MILLISECONDS)).ConfigureAwait(false);
        if (finished != completion.Task)
            return new TimeoutException($"Communicator {communicatorId} of machine {machineId} didn't identify its board within {Constants.IDENTIFY_TIMEOUT_MILLISECONDS} ms.");
        return await completion.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the status of a machine, or null if it doesn't exist.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns>The status, or null if the machine doesn't exist.</returns>
    public MachineQueueStatus? GetMachineQueueStatus(uint machineId) =>
        machines.TryGetValue(machineId, out MachineIo? machineIo) ? machineIo.Status : null;

    /// <summary>
    /// Returns a machine by its id. Use <see cref="Machine.CurrentState"/>, <see cref="Machine.LatestQueuedState"/>,
    /// <see cref="Machine.Measured"/> and <see cref="Machine.LiveAdjustments"/> to read its state.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns>The machine, or null if no machine has that id.</returns>
    public Machine? GetMachine(uint machineId) =>
        machines.TryGetValue(machineId, out MachineIo? machineIo) ? machineIo.Machine : null;

    /// <summary>
    /// Returns a machine by its name, for example so a script can find a machine another script added.
    /// </summary>
    /// <param name="name">The machine's name (<see cref="Machine.Name"/>), compared exactly.</param>
    /// <returns>The machine with the lowest id of those with that name, or null if none has it.</returns>
    public Machine? GetMachine(string name) =>
        machines.Values.Select(machineIo => machineIo.Machine).Where(machine => machine.Name == name)
            .OrderBy(machine => machine.Id).FirstOrDefault();

    /// <summary>
    /// Rebuilds a machine with the initialization routine given to <see cref="AddMachineQueue"/>: every board is reset,
    /// the machine starts again from an empty state (its triggers are kept), every queued command is discarded, faults
    /// are cleared and the routine runs. All axes end up unhomed. The engine does this on its own after a communication
    /// fault that needs it; call this to retry after <see cref="Machines.Faults.FaultType.InitializationFailed"/>.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns>The routine's result, or an error if the machine doesn't exist, has no routine or has a board
    /// disconnected.</returns>
    public Task<Result> ReinitializeAsync(uint machineId)
    {
        if (!machines.ContainsKey(machineId))
            return Task.FromResult<Result>(new ArgumentException($"Machine {machineId} doesn't exist."));
        if (!Running)
            return Task.FromResult<Result>(new InvalidOperationException("The engine isn't running."));

        TaskCompletionSource<Result> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ioManager.Post(new ReinitializeMessage(machineId, completion));
        return completion.Task;
    }

    /// <summary>
    /// Estimates how long commands would take if they were enqueued now, without enqueuing them: they are planned from
    /// <see cref="Machine.LatestQueuedState"/> with a <see cref="Planning.MotionPlanner"/> on the calling thread, and
    /// only their durations are kept. Temperatures start from the measured ones, or
    /// <see cref="Constants.ESTIMATE_START_TEMPERATURE"/> if a thermometer hasn't reported one. Moves are solved at the
    /// machine's current <see cref="Motion.LiveAdjustments.SpeedFactor"/>.
    /// Homing counts <see cref="Constants.HOMING_ESTIMATE_SECONDS_PER_AXIS"/> per axis and is assumed to end where it is
    /// predicted to. A script call counts as its script's <see cref="Scripting.ScriptDefinition.Estimate"/>, from the
    /// machine at the call, and the commands after it are planned from the machine before it. A long program can take
    /// a while, so call this from a background thread (for example with <c>await Task.Run(...)</c>). While a program
    /// runs, read <see cref="Machine.RemainingRunTime"/> instead.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="commands">The commands, in order.</param>
    /// <param name="warnings">Receives why the estimate may be off (such as a script call whose script has no
    /// estimate, counted as zero), or null.</param>
    /// <returns>The estimated run time, or an error if the machine doesn't exist or a command is invalid.</returns>
    public Result<UnitsNet.Duration> EstimateRunTime(uint machineId, IEnumerable<ICommand> commands,
        ICollection<string>? warnings = null) =>
        EstimateRunTime(machineId, commands.AsUnbound(), warnings);

    /// <summary>
    /// Estimates how long unbound commands (such as a G-code program) would take if they were enqueued now, binding each
    /// as the engine would (see <see cref="EstimateRunTime(uint, IEnumerable{ICommand})"/>), so a command that doesn't
    /// fit the machine, such as one naming an axis it doesn't have, is reported before the program runs.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <param name="commands">The commands, in order.</param>
    /// <param name="warnings">Receives why the estimate may be off (such as a script call whose script has no
    /// estimate, counted as zero), or null.</param>
    /// <returns>The estimated run time, or an error if the machine doesn't exist or a command is invalid.</returns>
    public Result<UnitsNet.Duration> EstimateRunTime(uint machineId, IEnumerable<IUnboundCommand> commands,
        ICollection<string>? warnings = null)
    {
        if (!machines.TryGetValue(machineId, out MachineIo? machineIo))
            return new ArgumentException($"Machine {machineId} doesn't exist.");

        Machine machine = machineIo.Machine;
        Planning.RunTimePreview preview = new(
            machine.LatestQueuedState, commands, machine.Measured.GetTemp, machine.LiveAdjustments.SpeedFactor);
        preview.Advance(TimeSpan.MaxValue);
        foreach (string warning in preview.Warnings)
            warnings?.Add(warning);
        return preview.Error is null ? preview.Total : new InvalidOperationException(preview.Error);
    }

    /// <summary>
    /// Returns why shutting the machine down now would interrupt it, or null if it is idle: either it has commands
    /// that haven't resolved, or a temperature controller has a target above room temperature.
    /// Used to ask for confirmation before <see cref="Dispose"/>.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns>A short description of what the machine is doing, or null if it is idle or doesn't exist.</returns>
    public string? GetBusyReason(uint machineId)
    {
        if (!machines.TryGetValue(machineId, out MachineIo? machineIo))
            return null;

        Machine machine = machineIo.Machine;
        if (IsRunningCommands(machineId))
            return $"'{machine.Name}' is running commands";

        if (machine.CurrentState.Entities.TempControllers.Values.Any(controller => controller.TargetTemp > Units.DefaultUnits.RoomTemp))
            return $"'{machine.Name}' is heating";

        return null;
    }

    /// <summary>
    /// Returns true while a machine is running or pausing and has queued commands that haven't all run: some are
    /// planned but not yet resolved, or some are still waiting to be planned (such as the rest of a print behind a
    /// script call or a wait for a temperature). A command enqueued now would run only after them, so the desktop's jog
    /// buttons babystep instead.
    /// </summary>
    /// <param name="machineId">Id of the machine.</param>
    /// <returns>True if the machine is running commands, false if it is idle, paused, stopped or doesn't exist.</returns>
    public bool IsRunningCommands(uint machineId)
    {
        if (!machines.TryGetValue(machineId, out MachineIo? machineIo))
            return false;

        Machine machine = machineIo.Machine;
        return machineIo.Status is MachineQueueStatus.Running or MachineQueueStatus.Pausing &&
            (!ReferenceEquals(machine.LatestQueuedState, machine.CurrentState) || machine.RemainingRunTime > UnitsNet.Duration.Zero);
    }

    /// <summary>
    /// Returns why shutting the engine down now would interrupt a machine, or null if every machine is idle.
    /// </summary>
    /// <returns>A description for each busy machine, or null if none is busy.</returns>
    public string? GetBusyReason()
    {
        List<string> reasons = [.. machines.Keys.Select(GetBusyReason).OfType<string>()];
        return reasons.Count > 0 ? string.Join(Environment.NewLine, reasons) : null;
    }

    /// <summary>
    /// Shuts every machine down safely (an emergency stop stops motion and turns heaters and motors off), disconnects
    /// the boards and stops the engine's threads. Waits up to <see cref="Constants.ENGINE_SHUTDOWN_TIMEOUT_MILLISECONDS"/>.
    /// </summary>
    public void Dispose()
    {
        if (disposed)
            return;

        bool wasStarted;
        lock (startLock)
        {
            wasStarted = started;
            disposed = true;
        }

        if (!wasStarted)
            return;

        TaskCompletionSource<Result> shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ioManager.Post(new ShutdownMessage(shutdown));
        if (!shutdown.Task.Wait(Constants.ENGINE_SHUTDOWN_TIMEOUT_MILLISECONDS))
            EngineLogger.Log("Error: the engine didn't shut the boards down in time.");

        ioManager.Join(Constants.ENGINE_SHUTDOWN_TIMEOUT_MILLISECONDS);
        planner.Stop(Constants.ENGINE_SHUTDOWN_TIMEOUT_MILLISECONDS);
    }
}
