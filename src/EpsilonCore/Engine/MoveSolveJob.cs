using EpsilonCore.Motion;

namespace EpsilonCore.Engine;

/// <summary>
/// Which commands become ready to send once a <see cref="MoveSolveJob"/> is solved.
/// </summary>
internal enum SolveMode
{
    /// <summary>
    /// Every command in <see cref="MachineQueue.Queued"/> becomes ready to send.
    /// </summary>
    All,

    /// <summary>
    /// Commands in <see cref="MachineQueue.Queued"/> become ready to send until about half of the move commands have,
    /// because the later moves may still speed up once more moves are queued.
    /// </summary>
    Half,
}

/// <summary>
/// Moves to solve with <see cref="MachineQueue.SyncRoot"/> released, so solving doesn't block the communicators'
/// receive threads or callers sending immediate commands.
/// The result is only committed if <see cref="MachineQueue.PlanningGeneration"/> still equals <paramref name="Generation"/>,
/// because a pause, fault or emergency stop may have discarded the commands these moves belong to during the solve.
/// </summary>
/// <param name="Moves">
/// A copy of <see cref="MachineQueue.MoveQueue"/> holding the same <see cref="Move"/>s.
/// The copy can be solved while another thread clears the original queue.
/// </param>
/// <param name="Precisions">Precisions of the machine's motion system when the job was created.</param>
/// <param name="Mode">Which commands become ready to send once the moves are solved.</param>
/// <param name="Generation">The <see cref="MachineQueue.PlanningGeneration"/> when the job was created.</param>
internal sealed record MoveSolveJob(MoveQueue Moves, MotionSystemPrecisions Precisions, SolveMode Mode, ulong Generation);
