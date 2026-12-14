using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Tests for <see cref="MoveQueue"/>: moves solved together blend through their junctions.
/// </summary>
public class MoveQueueTests
{
    /// <summary>
    /// Two moves in a straight line keep the path speed through their junction, and the last one ends at rest.
    /// </summary>
    [Fact]
    public void StraightJunctionsKeepThePathSpeed()
    {
        (Move first, Move second) = SolveTwo((40, 20), (40, 30));

        Assert.True(first.EndDsDt.Hertz > 0, "The first move stopped at the junction.");
        Assert.Equal(first.EndDsDt.Hertz * first.PathLength, second.Points[0].ActualDsDt.Hertz * second.PathLength, 9);
        Assert.Equal(0, second.EndDsDt.Hertz);
    }

    /// <summary>
    /// A move that turns straight back stops at the junction.
    /// </summary>
    [Fact]
    public void ReversalsStopAtTheJunction()
    {
        (Move first, Move second) = SolveTwo((40, 20), (40, 10));

        Assert.Equal(0, first.EndDsDt.Hertz, 9);
        Assert.Equal(0, second.Points[0].ActualDsDt.Hertz, 9);
    }

    /// <summary>
    /// A move solved after a released one starts where it ended, at its speed.
    /// </summary>
    [Fact]
    public void MovesAfterAReleasedOneStartAtItsSpeed()
    {
        MachineStatePredicted machine = TestMachines.Scara(40, 10);
        Move first = GetMove(machine, (40, 20));
        Move second = GetMove(machine with { Entities = WithY(machine, 20) }, (40, 30));
        MoveQueue queue = new();
        queue.Add(first);
        queue.Add(second);
        queue.SolveAllMoves(machine.MotionSystem.Precisions);
        double junctionSpeed = first.EndDsDt.Hertz * first.PathLength;
        queue.Release();

        Move third = GetMove(machine with { Entities = WithY(machine, 30) }, (40, 35));
        queue.Add(third);
        queue.SolveAllMoves(machine.MotionSystem.Precisions);

        Assert.Equal(junctionSpeed, second.Points[0].ActualDsDt.Hertz * second.PathLength, 9);
        Assert.True(second.EndDsDt.Hertz > 0, "The second move stopped at its junction with the third.");
        Assert.Equal(0, third.EndDsDt.Hertz);
    }

    /// <summary>
    /// Solves two moves of the SCARA arm together, from (40, 10).
    /// </summary>
    /// <param name="firstTarget">The first move's target in mm.</param>
    /// <param name="secondTarget">The second move's target in mm.</param>
    /// <returns>The two moves, solved.</returns>
    private static (Move First, Move Second) SolveTwo((double X, double Y) firstTarget, (double X, double Y) secondTarget)
    {
        MachineStatePredicted machine = TestMachines.Scara(40, 10);
        Move first = GetMove(machine, firstTarget);
        MachineStatePredicted afterFirst = new MoveCommandRunner(machine).Run(firstTarget);
        Move second = GetMove(afterFirst, secondTarget);
        MoveQueue queue = new();
        queue.Add(first);
        queue.Add(second);
        queue.SolveAllMoves(machine.MotionSystem.Precisions);
        return (first, second);
    }

    /// <summary>
    /// Builds the move of a <see cref="MoveCommand"/> to a target.
    /// </summary>
    /// <param name="machine">The machine it starts from.</param>
    /// <param name="target">The target in mm.</param>
    /// <returns>The move, not solved.</returns>
    private static Move GetMove(MachineStatePredicted machine, (double X, double Y) target) =>
        Command(target).GetMove(machine).Value!;

    /// <summary>
    /// The machine's entities with its Y axis moved.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="y">Y in mm.</param>
    /// <returns>The entities.</returns>
    private static Entities WithY(MachineStatePredicted machine, double y) => machine.Entities with
    {
        AxesLinear = machine.Entities.AxesLinear.SetItem(1, machine.Entities.AxesLinear[1] with { Pos = Length.FromMillimeters(y) }),
    };

    /// <summary>
    /// A move of the SCARA arm's X and Y axes at 50 mm/s.
    /// </summary>
    /// <param name="target">The target in mm.</param>
    /// <returns>The command.</returns>
    private static MoveCommand Command((double X, double Y) target) => MoveCommand.New(
        ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(target.X)).Add(1, Length.FromMillimeters(target.Y)),
        Speed.FromMillimetersPerSecond(50)).Value!;

    /// <summary>
    /// Runs a move command on a machine state to get the machine after it.
    /// </summary>
    /// <param name="machine">The machine.</param>
    private sealed class MoveCommandRunner(MachineStatePredicted machine)
    {
        /// <summary>
        /// Runs a move to a target.
        /// </summary>
        /// <param name="target">The target in mm.</param>
        /// <returns>The machine after it.</returns>
        public MachineStatePredicted Run((double X, double Y) target) =>
            Command(target).EnqueueCommandSpecific(machine).ResultantMachine!;
    }
}
