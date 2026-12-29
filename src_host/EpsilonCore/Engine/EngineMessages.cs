using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Faults;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonCore.Engine;

/// <summary>
/// A message in the <see cref="Planner"/>'s inbox. The planner's thread handles them in the order they were posted.
/// </summary>
internal abstract record PlannerMessage;

/// <summary>
/// Starts planning for a machine. Posted by <see cref="EpsilonEngine.AddMachineQueue"/> before any of its commands.
/// </summary>
/// <param name="Io">The machine's I/O state, read by the planner only through its published values.</param>
internal sealed record AddMachinePlanMessage(MachineIo Io) : PlannerMessage;

/// <summary>
/// Commands to bind and plan, in order, after every command already sent to the machine.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Commands">The commands, in order.</param>
/// <param name="FrameId">The <see cref="PlanFrame.Id"/> of the script call they go into, or 0 for the end of the
/// bottom frame (the program). Dropped if that frame is gone, because its script was cancelled.</param>
internal sealed record CommandsEnqueuedMessage(uint MachineId, IReadOnlyList<IUnboundCommand> Commands, long FrameId = 0) : PlannerMessage;

/// <summary>
/// Sent by the <see cref="IoManager"/> after it discarded every unresolved command (pause, fault, emergency stop), or
/// the unfrozen ones to replan them after a speed factor change.
/// The planner discards its planned commands too and plans again from <paramref name="State"/>.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="State">The machine state to plan from, which becomes <see cref="Machine.LatestQueuedState"/>.</param>
/// <param name="Generation">The <see cref="MachineIo.Generation"/> after the discard. Planned commands from an older
/// generation are ignored by the <see cref="IoManager"/>.</param>
/// <param name="CommandsToRunAgain">After a pause, the commands the <see cref="IoManager"/> had that must run again
/// when the machine resumes, in order. Null when everything is discarded.</param>
/// <param name="LastAcceptedBatchId">The last <see cref="PlannedCommandsMessage.BatchId"/> the <see cref="IoManager"/>
/// accepted before the discard. Later batches never reached it, so after a pause their commands run again too.</param>
/// <param name="IsReplan">True when replanning after a speed factor change: nothing failed, so completion waiters are
/// kept and a halted planner stays halted.</param>
/// <param name="Barrier">An unresolved barrier the <see cref="IoManager"/> kept, which nothing may be planned past until it
/// resolves. Null if there is none.</param>
/// <param name="RestoreTimeScale">True to plan a <see cref="Commands.MotionCommands.RestoreTimeScaleCommand"/> first,
/// because the frozen moves are running on a slowed virtual clock.</param>
/// <param name="ContinueAfter">For a replan, the last kept move command: the replanned moves carry on its motion
/// (<see cref="Planning.MotionPlanner.ContinueAfter"/>), since it may end moving. Null to start at rest.</param>
internal sealed record ResetToMessage(
    uint MachineId,
    MachineStatePredicted State,
    ulong Generation,
    IReadOnlyList<ICommand>? CommandsToRunAgain,
    long LastAcceptedBatchId,
    bool IsReplan = false,
    QueuedCommand? Barrier = null,
    bool RestoreTimeScale = false,
    QueuedCommand? ContinueAfter = null) : PlannerMessage;

/// <summary>
/// An <see cref="IConditionalCommand"/> with an unpredictable result resolved, so planning can continue from its result.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Barrier">The command that resolved.</param>
/// <param name="State">The machine state after the command.</param>
/// <param name="Generation">The <see cref="MachineIo.Generation"/> when it resolved.</param>
internal sealed record BarrierResolvedMessage(uint MachineId, QueuedCommand Barrier, MachineStatePredicted State, ulong Generation) : PlannerMessage;

/// <summary>
/// The machine is running again (resumed or faults cleared), so the planner continues planning.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
internal sealed record ResumePlanningMessage(uint MachineId) : PlannerMessage;

/// <summary>
/// Completes <paramref name="Completion"/> once every command enqueued before this message has resolved.
/// The planner passes it on to the <see cref="IoManager"/> (as a <see cref="PlannerIdleMessage"/>) once it has planned
/// all of them.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Completion">Completed with success, or with the reason the commands didn't all resolve.</param>
/// <param name="FrameId">The <see cref="PlanFrame.Id"/> whose commands to wait for, or 0 for every command.</param>
internal sealed record WaitForCompletionMessage(uint MachineId, TaskCompletionSource<Result> Completion, long FrameId = 0) : PlannerMessage;

/// <summary>
/// A script called with <see cref="Commands.ScriptCommands.RunScriptCommand"/> returned, on its own thread. Once its
/// frame has planned every command, the frame is popped and the frame below carries on. Not sent for a cancelled script.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="FrameId">The script's <see cref="PlanFrame.Id"/>.</param>
/// <param name="Result">Success, or why the script failed, which stops planning with
/// <see cref="Machines.Faults.FaultType.ScriptFailed"/>.</param>
internal sealed record ScriptReturnedMessage(uint MachineId, long FrameId, Result Result) : PlannerMessage;

/// <summary>
/// A <see cref="Planner"/> worker has finished with a machine, so the scheduler may give it to a worker again.
/// </summary>
/// <param name="Plan">The machine's plan.</param>
internal sealed record WorkerDoneMessage(MachinePlan Plan) : PlannerMessage;

/// <summary>
/// Stops the planner's threads.
/// </summary>
internal sealed record StopPlannerMessage : PlannerMessage;

/// <summary>
/// A message in the <see cref="IoManager"/>'s inbox. The I/O thread handles them in the order they were posted.
/// </summary>
internal abstract record IoMessage;

/// <summary>
/// Starts managing a machine's boards. Posted by <see cref="EpsilonEngine.AddMachineQueue"/>.
/// </summary>
/// <param name="Io">The machine's I/O state.</param>
internal sealed record AddMachineIoMessage(MachineIo Io) : IoMessage;

/// <summary>
/// Starts tracking a board connected with <see cref="EpsilonEngine.ConnectBoardAsync"/>.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Communicator">The board's communicator.</param>
internal sealed record AddBoardMessage(uint MachineId, ICommunicator Communicator) : IoMessage;

/// <summary>
/// Asks for a board's identity, from <see cref="EpsilonEngine.IdentifyBoardAsync"/>.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="CommunicatorId">Id of the board's communicator.</param>
/// <param name="Completion">Completed with the identity, or with why the board can't be used.</param>
internal sealed record IdentifyBoardMessage(uint MachineId, uint CommunicatorId, TaskCompletionSource<Result<BoardIdentity>> Completion) : IoMessage;

/// <summary>
/// A frame received from a board, already split from the byte stream and checked by a <see cref="FrameSplitter"/> on
/// the communicator's receive thread.
/// </summary>
/// <param name="Communicator">The communicator the frame came from.</param>
/// <param name="Content">The frame's content (after <see cref="Framing.Decode"/>), or null for a frame that failed its
/// checks, so the link asks the board to resend.</param>
/// <param name="ReceivedAt">Host time (<see cref="HostClock.NowSeconds"/>) the frame's last byte arrived, for clock
/// sync.</param>
internal sealed record FrameReceivedMessage(ICommunicator Communicator, byte[]? Content, double ReceivedAt) : IoMessage;

/// <summary>
/// Planned commands, in order, handed from the <see cref="Planner"/> to the <see cref="IoManager"/> to send.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="BatchId">Increases by one for every batch of the machine.</param>
/// <param name="Generation">The planner's generation when it planned them. Ignored if it isn't the
/// <see cref="MachineIo.Generation"/>, because the commands were discarded while they were being planned.</param>
/// <param name="Commands">The planned commands, in order.</param>
internal sealed record PlannedCommandsMessage(uint MachineId, long BatchId, ulong Generation, IReadOnlyList<QueuedCommand> Commands) : IoMessage;

/// <summary>
/// The planner stopped planning a machine because of an invalid command or an internal error.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Generation">The planner's generation when it failed.</param>
/// <param name="FaultType">The fault to latch.</param>
/// <param name="Message">What went wrong.</param>
internal sealed record PlanFailedMessage(uint MachineId, ulong Generation, FaultType FaultType, string Message) : IoMessage;

/// <summary>
/// The planner has handed off every command enqueued before a <see cref="WaitForCompletionMessage"/>.
/// The <see cref="IoManager"/> completes <paramref name="Completion"/> once they have all resolved.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Generation">The planner's generation.</param>
/// <param name="Completion">Completed with success, or with the reason the commands didn't all resolve.</param>
/// <param name="FrameId">The <see cref="WaitForCompletionMessage.FrameId"/> it waits for, kept when a replan passes it
/// back to the planner.</param>
internal sealed record PlannerIdleMessage(uint MachineId, ulong Generation, TaskCompletionSource<Result> Completion, long FrameId = 0) : IoMessage;

/// <summary>
/// An immediate command to validate, send and apply on the I/O thread.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Command">The immediate command.</param>
/// <param name="Messages">The command's messages.</param>
/// <param name="Completion">Completed with the result of sending the command.</param>
internal sealed record SendImmediateMessage(
    uint MachineId,
    IImmediateCommand Command,
    IImmutableList<BoardMessage> Messages,
    TaskCompletionSource<Result> Completion) : IoMessage;

/// <summary>
/// An emergency stop was already sent from the caller's thread. The I/O thread applies it on the host.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Messages">The emergency stop messages, which the I/O thread sends again through each board's link.</param>
/// <param name="Failures">Names of the communicators the emergency stop couldn't be sent with.</param>
/// <param name="Completion">Completed once the emergency stop is applied on the host.</param>
internal sealed record EmergencyStopSentMessage(
    uint MachineId,
    IImmutableList<BoardMessage> Messages,
    IReadOnlyList<string> Failures,
    TaskCompletionSource<Result> Completion) : IoMessage;

/// <summary>
/// Asks the <see cref="IoManager"/> to rebuild a machine with its initialization routine (see
/// <see cref="EpsilonEngine.ReinitializeAsync"/>).
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Completion">Completed when the routine finishes, or with an error if it can't start.</param>
internal sealed record ReinitializeMessage(uint MachineId, TaskCompletionSource<Result> Completion) : IoMessage;

/// <summary>
/// A machine's initialization routine finished, on a thread-pool thread.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="Result">What the routine returned, or the exception it threw.</param>
internal sealed record InitializationFinishedMessage(uint MachineId, Result Result) : IoMessage;

/// <summary>
/// An attempt to make and open a reattached board's communicator finished, on a thread-pool thread.
/// </summary>
/// <param name="MachineId">Id of the machine.</param>
/// <param name="CommunicatorId">The board's communicator id.</param>
/// <param name="Communicator">The open communicator, subscribed to, or why it couldn't be made.</param>
internal sealed record ReattachAttemptedMessage(uint MachineId, uint CommunicatorId, Result<ICommunicator> Communicator) : IoMessage;

/// <summary>
/// Shuts every board down safely, disconnects the communicators and stops the I/O thread.
/// </summary>
/// <param name="Completion">Completed once the boards were told to shut down.</param>
internal sealed record ShutdownMessage(TaskCompletionSource<Result> Completion) : IoMessage;
