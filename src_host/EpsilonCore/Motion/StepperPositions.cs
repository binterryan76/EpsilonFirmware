using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonMotion;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Motion;

/// <summary>
/// Board steppers' positions in substeps (1/256 microstep, <see cref="EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP"/>)
/// and the machine state they belong to. The host counts each board stepper's substeps as the commands that move it
/// resolve (<see cref="Track"/>), so when a board stops mid-move and reports where its steppers are
/// (<c>STEPPER_POSITIONS</c>, in microsteps: a stepper at rest is always on a whole microstep), the I/O thread works
/// out where each one is in the host's frame and <see cref="Apply"/> moves the axes there. Counting in substeps lets a
/// command end between microsteps while the motion goes on. Pure: no queue, communicator, lock or thread.
/// </summary>
public static class StepperPositions
{
    /// <summary>
    /// Updates the substep counts for a message of a resolved command: <c>CONFIG_STEPPER</c> sets the stepper's
    /// count to 0 and <c>MOVE</c> adds each of its steppers' net change. Other messages change nothing.
    /// </summary>
    /// <param name="counts">Each board stepper's substep count, keyed by communicator id and board stepper.</param>
    /// <param name="message">The message.</param>
    public static void Track(IDictionary<(uint CommunicatorId, byte Stepper), long> counts, BoardMessage message)
    {
        if (message.Bytes.Length <= 0 || message.Bytes[0] is not ((byte)CommandCode.MOVE or (byte)CommandCode.CONFIG_STEPPER))
            return;

        Result<DecodedMessage> decoded = CommunicationSchema.Decode(message.Bytes.AsSpan());
        if (decoded.IsError)
            return;

        if (message.Bytes[0] == (byte)CommandCode.CONFIG_STEPPER)
        {
            counts[(message.CommunicatorId, (byte)decoded.Value!["stepper"].Bits)] = 0;
            return;
        }

        foreach ((byte stepper, long substeps) in NetSubsteps(decoded.Value!))
        {
            (uint, byte) key = (message.CommunicatorId, stepper);
            counts[key] = (counts.TryGetValue(key, out long count) ? count : 0) + substeps;
        }
    }

    /// <summary>
    /// Updates the substep counts for a resolved homing command (<c>MOVE_INTO_ENDSTOPS</c>): each board's result says
    /// how many microsteps each of its steppers moved. Results that can't be decoded change nothing.
    /// </summary>
    /// <param name="counts">Each board stepper's substep count, keyed by communicator id and board stepper.</param>
    /// <param name="outcomes">The command's outcome on each board, keyed by communicator id.</param>
    public static void TrackHoming(IDictionary<(uint CommunicatorId, byte Stepper), long> counts,
        IReadOnlyDictionary<uint, CommandOutcome> outcomes)
    {
        foreach ((uint communicatorId, CommandOutcome outcome) in outcomes)
        {
            if (outcome.Data.IsEmpty)
                continue;
            Result<DecodedMessage> result = CommunicationSchema.DecodeResult(nameof(CommandCode.MOVE_INTO_ENDSTOPS), outcome.Data.AsSpan());
            if (result.IsError)
                continue;
            foreach (ImmutableArray<RawValue> endstop in result.Value!.Entries("endstops"))
            {
                long microsteps = (long)endstop[3].Bits;
                if (endstop[2].Bits >= 8 || microsteps == 0)
                    continue;
                (uint, byte) key = (communicatorId, (byte)endstop[2].Bits);
                counts[key] = (counts.TryGetValue(key, out long count) ? count : 0) +
                    (microsteps * EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP);
            }
        }
    }

    /// <summary>
    /// Updates the substep counts for a resolved probing command (<c>PROBE</c>): its result says how many microsteps
    /// each of its steppers moved before it stopped. Results that can't be decoded change nothing.
    /// </summary>
    /// <param name="counts">Each board stepper's substep count, keyed by communicator id and board stepper.</param>
    /// <param name="outcomes">The command's outcome on each board, keyed by communicator id.</param>
    public static void TrackProbe(IDictionary<(uint CommunicatorId, byte Stepper), long> counts,
        IReadOnlyDictionary<uint, CommandOutcome> outcomes)
    {
        foreach ((uint communicatorId, CommandOutcome outcome) in outcomes)
        {
            if (outcome.Data.IsEmpty)
                continue;
            Result<DecodedMessage> result = CommunicationSchema.DecodeResult(nameof(CommandCode.PROBE), outcome.Data.AsSpan());
            if (result.IsError)
                continue;
            foreach (ImmutableArray<RawValue> stepper in result.Value!.Entries("steppers"))
            {
                long microsteps = (long)stepper[2].Bits;
                if (stepper[0].Bits >= 8 || microsteps == 0)
                    continue;
                (uint, byte) key = (communicatorId, (byte)stepper[0].Bits);
                counts[key] = (counts.TryGetValue(key, out long count) ? count : 0) +
                    (microsteps * EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP);
            }
        }
    }

    /// <summary>
    /// How far a <c>MOVE</c> moves each of its steppers: the sum of its segments' positions, exact because each segment
    /// ends on a whole substep.
    /// </summary>
    /// <param name="move">The decoded <c>MOVE</c>.</param>
    /// <returns>Each listed stepper and its change in substeps.</returns>
    public static IReadOnlyList<(byte Stepper, long Substeps)> NetSubsteps(DecodedMessage move)
    {
        List<(byte, long)> changes = [];
        ulong duration = move["duration"].Bits;
        ulong steppers = move["steppers"].Bits;
        IReadOnlyList<ImmutableArray<RawValue>> segments = move.Entries("segments");
        int next = 0;
        for (int stepper = 0; stepper < 8; stepper++)
        {
            if ((steppers & (1ul << stepper)) == 0)
                continue;

            // Each stepper's segments add up to the duration, lowest stepper first.
            long substeps = 0;
            ulong elapsed = 0;
            while (elapsed < duration && next < segments.Count)
            {
                elapsed += segments[next][0].Bits;
                substeps += (long)segments[next][1].Bits;
                next++;
            }
            changes.Add(((byte)stepper, substeps));
        }

        return changes;
    }

    /// <summary>
    /// Each board stepper's position in substeps of the host's frame (its actuator's position times
    /// <see cref="IStepper.MicrostepsPerUnit"/> times <see cref="EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP"/>) for the
    /// machine's axis positions, by inverse kinematics. Steppers whose actuator has no position are left out.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>Each stepper's position, keyed by communicator id and board stepper, or an error if the kinematics
    /// fail.</returns>
    public static Result<Dictionary<(uint CommunicatorId, byte Stepper), double>> HostSubsteps(MachineStatePredicted machine)
    {
        Result<(List<Length?> Linear, List<Angle?> Rotational)> actuators = ActuatorPositions(machine);
        if (actuators.IsError)
            return actuators.Exception;

        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
        Dictionary<(uint, byte), double> substeps = [];
        for (int i = 0; i < system.ActuatorsLinear.Count; i++)
            if (Key(machine, system.ActuatorsLinear[i]) is ((uint, byte) key, IStepper stepper) && actuators.Value.Linear[i] is Length position)
                substeps[key] = position.Meters * stepper.MicrostepsPerUnit * EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP;
        for (int i = 0; i < system.ActuatorsRotational.Count; i++)
            if (Key(machine, system.ActuatorsRotational[i]) is ((uint, byte) key, IStepper stepper) && actuators.Value.Rotational[i] is Angle position)
                substeps[key] = position.Radians * stepper.MicrostepsPerUnit * EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP;
        return substeps;
    }

    /// <summary>
    /// Moves the machine's axes to where its board steppers really are: each listed stepper's actuator is put at its
    /// position, and forward kinematics gives the axes. Axes stay homed. Axes without a position, and actuators that
    /// no board drives or that aren't listed, are unchanged; if no listed stepper is half a substep or more from where
    /// the axes put it, the machine is returned unchanged.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="hostSubsteps">Where each board stepper is, in substeps of the host's frame (see
    /// <see cref="HostSubsteps"/>), keyed by communicator id and board stepper.</param>
    /// <returns>The machine with its axes moved, or an error if the kinematics fail.</returns>
    public static Result<MachineStatePredicted> Apply(MachineStatePredicted machine,
        IReadOnlyDictionary<(uint CommunicatorId, byte Stepper), double> hostSubsteps)
    {
        Result<(List<Length?> Linear, List<Angle?> Rotational)> actuators = ActuatorPositions(machine);
        if (actuators.IsError)
            return actuators.Exception;

        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
        List<Length?> actuatorsLinear = actuators.Value.Linear;
        List<Angle?> actuatorsRotational = actuators.Value.Rotational;
        bool changed = false;
        for (int i = 0; i < system.ActuatorsLinear.Count; i++)
            if (Key(machine, system.ActuatorsLinear[i]) is ((uint, byte) key, IStepper stepper) && actuatorsLinear[i] is Length position &&
                hostSubsteps.TryGetValue(key, out double substeps))
            {
                double perMeter = stepper.MicrostepsPerUnit * EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP;
                changed |= Math.Abs(substeps - (position.Meters * perMeter)) >= 0.5;
                actuatorsLinear[i] = Length.FromMeters(substeps / perMeter);
            }
        for (int i = 0; i < system.ActuatorsRotational.Count; i++)
            if (Key(machine, system.ActuatorsRotational[i]) is ((uint, byte) key, IStepper stepper) && actuatorsRotational[i] is Angle position &&
                hostSubsteps.TryGetValue(key, out double substeps))
            {
                double perRadian = stepper.MicrostepsPerUnit * EpsilonMotion.CurveFitter.SUBSTEPS_PER_MICROSTEP;
                changed |= Math.Abs(substeps - (position.Radians * perRadian)) >= 0.5;
                actuatorsRotational[i] = Angle.FromRadians(substeps / perRadian);
            }
        if (!changed)
            return machine;

        Result<(IImmutableList<Length?>, IImmutableList<Angle?>)> forward = system.ForwardKinematics(actuatorsLinear, actuatorsRotational);
        if (forward.IsError)
            return forward.Exception;

        IImmutableList<AxisLinear> axesLinear = system.GetAxesLinear(machine.Entities);
        IImmutableList<AxisRotational> axesRotational = system.GetAxesRotational(machine.Entities);
        IImmutableDictionary<uint, AxisLinear> newLinear = machine.Entities.AxesLinear;
        for (int i = 0; i < system.AxisIdsLinear.Count; i++)
            if (axesLinear[i].Pos is not null && forward.Value.Item1[i] is Length position)
                newLinear = newLinear.SetItem(system.AxisIdsLinear[i], axesLinear[i] with { Pos = position });
        IImmutableDictionary<uint, AxisRotational> newRotational = machine.Entities.AxesRotational;
        for (int i = 0; i < system.AxisIdsRotational.Count; i++)
            if (axesRotational[i].Pos is not null && forward.Value.Item2[i] is Angle position)
                newRotational = newRotational.SetItem(system.AxisIdsRotational[i], axesRotational[i] with { Pos = position });

        return machine.WithAxes(newLinear, newRotational);
    }

    /// <summary>
    /// The machine's actuator positions for its axis positions, by inverse kinematics.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The linear and rotational actuators' positions (null where unknown), or an error if the kinematics
    /// fail.</returns>
    private static Result<(List<Length?> Linear, List<Angle?> Rotational)> ActuatorPositions(MachineStatePredicted machine)
    {
        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
        Result<(IImmutableList<Length?>, IImmutableList<Angle?>)> inverse = system.InverseKinematics(
            [.. system.GetAxesLinear(machine.Entities).Select(axis => axis.Pos)],
            [.. system.GetAxesRotational(machine.Entities).Select(axis => axis.Pos)]);
        if (inverse.IsError)
            return inverse.Exception;
        return ([.. inverse.Value.Item1], [.. inverse.Value.Item2]);
    }

    /// <summary>
    /// Finds an actuator's board stepper.
    /// </summary>
    /// <param name="machine">The machine, for its boards.</param>
    /// <param name="actuator">The actuator.</param>
    /// <returns>Its key (communicator id and board stepper) and the stepper, or null if no board drives it.</returns>
    private static ((uint, byte) Key, IStepper Stepper)? Key(MachineStatePredicted machine, IActuator actuator)
    {
        if (actuator is not IStepper { BoardStepper: byte boardStepper } stepper ||
            stepper.BoardId < 0 || !machine.Entities.Boards.TryGetValue((uint)stepper.BoardId, out Board? board))
            return null;
        return ((board.CommunicatorId, boardStepper), stepper);
    }
}
