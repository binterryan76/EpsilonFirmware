using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Extrusion;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Motion.Shaping;
using EpsilonMotion;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using UnitsNet;

namespace EpsilonCore.Planning;

/// <summary>
/// One command released by the <see cref="MotionPlanner"/>, in order: what it places in the
/// <see cref="TrajectoryEncoder{TItem, TState}"/>'s stream, and gets back from it.
/// </summary>
/// <param name="Command">The command, solved.</param>
/// <param name="Move">Its solved move, or null if it isn't a move command (or its move has no points).</param>
public sealed record ReleasedCommand(QueuedCommand Command, Move? Move);

/// <summary>
/// Connects the <see cref="MotionPlanner"/> to the <see cref="TrajectoryEncoder{TItem, TState}"/>, which knows nothing
/// about commands or machines: it reads a machine's <see cref="MotionConfig"/>, turns each released command into a
/// stream item (a move's board steppers' raw motion in substeps, with their filters and pressure advance), and turns
/// the stream's entries back into <see cref="QueuedCommand"/>s.
/// </summary>
public static class MotionStream
{
    /// <summary>
    /// Each machine's <see cref="MotionConfig"/>, built on first use. The encoder reads it many times per slice, and
    /// machines are immutable, so it never goes stale. Thread safe; entries go when their machine is collected.
    /// </summary>
    private static readonly ConditionalWeakTable<MachineStatePredicted, MotionConfig> configs = [];

    /// <summary>
    /// The settings of a machine that the encoder needs.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>Its smooth time, every extruder's window, every input shaper and each board's clock (the first board
    /// with each communicator id).</returns>
    public static MotionConfig Config(MachineStatePredicted machine) => configs.GetValue(machine, BuildConfig);

    /// <summary>
    /// How much longer than planned a run of moves from rest to rest takes in the stream (see
    /// <see cref="MotionConfig.RestTime"/>).
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The extra time.</returns>
    public static Duration RestTime(MachineStatePredicted machine) => Config(machine).RestTime;

    /// <summary>
    /// Builds a machine's <see cref="MotionConfig"/>.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>Its settings.</returns>
    private static MotionConfig BuildConfig(MachineStatePredicted machine)
    {
        Dictionary<uint, Frequency> clocks = [];
        foreach (Board board in machine.Entities.Boards.Values)
            clocks.TryAdd(board.CommunicatorId, board.ClockFrequency);
        return new MotionConfig(
            machine.MotionSystem.SmoothTime,
            [.. machine.Entities.Extruders.Values.Select(extruder => extruder.PressureAdvanceSmoothTime)],
            [.. machine.MotionSystem.InputShapers.Values],
            clocks.ToImmutableDictionary());
    }

    /// <summary>
    /// Turns a released command into its stream item: a move with its board steppers' raw motion, or a command with
    /// its duration and whether it needs the machine at rest.
    /// </summary>
    /// <param name="released">The released command.</param>
    /// <returns>The item, carrying <paramref name="released"/>.</returns>
    public static StreamItem<ReleasedCommand, MachineStatePredicted> ToItem(ReleasedCommand released)
    {
        QueuedCommand command = released.Command;
        MachineStatePredicted before = command.InitialMachine ?? command.ResultantMachine!;
        if (released.Move is Move move)
            return new MoveItem<ReleasedCommand, MachineStatePredicted>(released, before, command.ResultantMachine,
                [.. move.Points.Select(point => point.Time.Seconds)], [.. Paths(move, before)]);
        return new CommandItem<ReleasedCommand, MachineStatePredicted>(released, before, command.ResultantMachine,
            command.ExpectedDuration, NeedsRest(command));
    }

    /// <summary>
    /// True for a command the board can't run while the steppers move: one that needs zero velocity, a conditional
    /// command, or one that takes time.
    /// </summary>
    /// <param name="command">A command that isn't a move.</param>
    /// <returns>True if it needs the machine at rest.</returns>
    private static bool NeedsRest(QueuedCommand command) =>
        command.Command.RequiresZeroVelocity || command.Command is IConditionalCommand || command.ExpectedDuration > Duration.Zero;

    /// <summary>
    /// The raw motion of each of a move's steppers that a board drives, with its filter and pressure advance.
    /// </summary>
    /// <param name="move">The solved move.</param>
    /// <param name="machine">The machine the move starts from, for its boards, extruders and input shapers.</param>
    /// <returns>Each stepper's path, linear actuators first.</returns>
    private static IEnumerable<StepperPath> Paths(Move move, MachineStatePredicted machine)
    {
        foreach ((IStepper stepper, int index, bool isLinear) in Steppers(move))
        {
            if (Key(stepper, machine) is not (uint communicatorId, byte slot))
                continue;
            uint actuatorId = ((IActuator)stepper).Id;
            Extruder? extruder = isLinear && move.KinematicSystem.ExtrusionActuatorsLinear[index]
                ? machine.Entities.Extruders.Values.FirstOrDefault(candidate => candidate.ActuatorId == actuatorId)
                : null;
            Duration advance = extruder is not null && PushesFilament(move, extruder, machine) ? extruder.PressureAdvance : Duration.Zero;

            ImmutableArray<double> positions = [.. move.Points.Select(point => (isLinear
                ? point.ActuatorPositionsLinear[index]?.Meters ?? 0
                : point.ActuatorPositionsRotational[index]?.Radians ?? 0) * stepper.MicrostepsPerUnit * CurveFitter.SUBSTEPS_PER_MICROSTEP)];
            // Only extruders (linear actuators) are advanced, and only their speed is read then.
            ImmutableArray<double> velocities = advance > Duration.Zero
                ? [.. move.Points.Select(point => (point.ActuatorPositionDerivatives1Linear[index]?.Meters ?? 0) * point.ActualDsDt.PerSecond * stepper.MicrostepsPerUnit * CurveFitter.SUBSTEPS_PER_MICROSTEP)]
                : [];

            yield return new StepperPath(
                new StepperInfo(stepper.Name, communicatorId, slot, stepper.MicrostepsPerUnit, stepper.FitTolerance),
                extruder?.PressureAdvanceSmoothTime,
                extruder is null ? machine.MotionSystem.InputShapers.GetValueOrDefault(new ActuatorKey(isLinear, actuatorId)) : null,
                advance,
                positions,
                velocities);
        }
    }

    /// <summary>
    /// The steppers of a move's kinematic system that a board drives, with their actuator index.
    /// </summary>
    /// <param name="move">The move.</param>
    /// <returns>Each stepper, its actuator index and whether it is linear.</returns>
    private static IEnumerable<(IStepper Stepper, int Index, bool IsLinear)> Steppers(Move move)
    {
        for (int i = 0; i < move.KinematicSystem.ActuatorsLinear.Count; i++)
            if (move.KinematicSystem.ActuatorsLinear[i] is IStepper { BoardStepper: not null } stepper)
                yield return (stepper, i, true);
        for (int i = 0; i < move.KinematicSystem.ActuatorsRotational.Count; i++)
            if (move.KinematicSystem.ActuatorsRotational[i] is IStepper { BoardStepper: not null } stepper)
                yield return (stepper, i, false);
    }

    /// <summary>
    /// Finds a stepper's key: its board's communicator id and its board stepper.
    /// </summary>
    /// <param name="stepper">The stepper.</param>
    /// <param name="machine">The machine, for its boards.</param>
    /// <returns>The key, or null if no board drives it.</returns>
    private static (uint, byte)? Key(IStepper stepper, MachineStatePredicted machine)
    {
        // An inactive board gets no MOVEs, so it can't run dry.
        if (stepper.BoardId < 0 || stepper.BoardStepper is not byte boardStepper ||
            !machine.Entities.Boards.TryGetValue((uint)stepper.BoardId, out Board? board) ||
            machine.IsInactive(new BoardKey(board.Id)))
            return null;
        return (board.CommunicatorId, boardStepper);
    }

    /// <summary>
    /// Whether pressure advance applies to an extruder during a move: the toolhead moves (an axis that isn't a filament
    /// axis changes) and the extruder's filament axis moves forward. Retracts, unretracts and filament-only moves are
    /// left alone.
    /// </summary>
    /// <param name="move">The move.</param>
    /// <param name="extruder">The extruder.</param>
    /// <param name="machine">The machine the move starts from.</param>
    /// <returns>True if the extruder's motion is advanced.</returns>
    private static bool PushesFilament(Move move, Extruder extruder, MachineStatePredicted machine)
    {
        CompositeKinematicSystem system = move.KinematicSystem;
        int axis = system.AxisIdsLinear.IndexOf(extruder.AxisId);
        if (axis < 0 || !(move.AxisComponentDistancesLinear[axis]?.Meters > 0))
            return false;
        double linearPrecision = machine.MotionSystem.Precisions.PrecisionLinear.Meters;
        double rotationalPrecision = machine.MotionSystem.Precisions.PrecisionRotational.Radians;
        for (int i = 0; i < system.AxisIdsLinear.Count; i++)
            if (!system.ExtrusionAxesLinear[i] && Math.Abs(move.AxisComponentDistancesLinear[i]?.Meters ?? 0) > linearPrecision)
                return true;
        return move.AxisComponentDistancesRotational.Any(distance => Math.Abs(distance?.Radians ?? 0) > rotationalPrecision);
    }

    /// <summary>
    /// Turns a stream entry back into the command the boards run: a slice becomes a <see cref="TrajectorySlice"/>
    /// command, and a placed command is marked as a stream boundary or not (a move command also loses its duration,
    /// because it is a point in time on the stream).
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The command.</returns>
    /// <exception cref="ArgumentException">Thrown for an entry that is neither a slice nor a placed item.</exception>
    public static QueuedCommand ToCommand(StreamEntry<ReleasedCommand, MachineStatePredicted> entry) => entry switch
    {
        SliceEntry<ReleasedCommand, MachineStatePredicted> slice =>
            new(ErrorLevel.Success, "Trajectory slice", new TrajectorySlice(slice.Start, slice.End), slice.State, slice.State)
            {
                ExpectedDuration = Duration.FromSeconds(slice.End - slice.Start),
                Messages = [.. slice.Messages],
                StepperSubstepsAtEnd = slice.SubstepsAtEnd,
                IsStreamBoundary = false,
            },
        PlacedEntry<ReleasedCommand, MachineStatePredicted> { IsMove: true } placed =>
            placed.Item.Command with { ExpectedDuration = Duration.Zero, IsStreamBoundary = placed.IsStreamBoundary },
        PlacedEntry<ReleasedCommand, MachineStatePredicted> placed =>
            placed.Item.Command with { IsStreamBoundary = placed.IsStreamBoundary },
        _ => throw new ArgumentException($"Unknown stream entry {entry.GetType().Name}.", nameof(entry)),
    };
}
