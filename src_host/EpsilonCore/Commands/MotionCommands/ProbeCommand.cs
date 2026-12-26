using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Planning;
using EpsilonCore.Probing;
using EpsilonMotion;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.MotionCommands;

/// <summary>
/// Measures the bed's height under a <see cref="ZProbe"/>: the nozzle moves straight down (its Z axis, X and Y held)
/// at the probe's <see cref="ZProbe.Speed"/> until the probe triggers, then stops at once. This is a conditional
/// command and a barrier (<see cref="IsResultPredictable"/> is false): nothing after it is planned until it resolves.
///
/// Every stepper that moving Z down moves (worked out from the kinematics at the start, so a delta's three towers all
/// move) gets a speed and acceleration in proportion, and must be on the probe's board. The board sends one
/// <c>PROBE</c> and reports where each stepper was when the probe started reading triggered, finer than a microstep,
/// and how far it moved before it stopped. <see cref="Resolve"/> turns the first into a <see cref="ProbeMeasurement"/>
/// (forward kinematics, then physical positions, then the probe's offsets) added to
/// <see cref="MachineStatePredicted.ProbeMeasurements"/>, and the second into the axes' new positions. Probing gives up
/// once Z would pass its <see cref="AxisLinear.PosMin"/> (or after <see cref="Timeout"/>), which fails the command.
/// </summary>
/// <param name="ProbeId">Id of the <see cref="ZProbe"/> in <see cref="Entities.ZProbes"/>.</param>
/// <param name="LineNumber">Optional line number for commands that come from a program.</param>
public record ProbeCommand(uint ProbeId, uint? LineNumber = null) : IConditionalCommand
{
    /// <summary>
    /// One stepper that moves while probing.
    /// </summary>
    /// <param name="IsLinear">True if it is in <see cref="CompositeKinematicSystem.ActuatorsLinear"/>, false if in
    /// <see cref="CompositeKinematicSystem.ActuatorsRotational"/>.</param>
    /// <param name="Index">Its index in that list.</param>
    /// <param name="Stepper">The stepper.</param>
    /// <param name="BoardStepper">Its board stepper.</param>
    /// <param name="Speed">Its speed in microsteps per second; the sign is the direction.</param>
    /// <param name="Acceleration">Its acceleration in microsteps per second squared, positive.</param>
    private sealed record ProbeStepper(bool IsLinear, int Index, IStepper Stepper, byte BoardStepper, double Speed, double Acceleration);

    /// <summary>
    /// Everything probing needs, worked out from the machine it starts from.
    /// </summary>
    /// <param name="Probe">The probe.</param>
    /// <param name="Input">The digital input the probe reads.</param>
    /// <param name="Board">The board of the input's pin.</param>
    /// <param name="Steppers">The steppers that move.</param>
    /// <param name="ActuatorsLinear">The linear actuators' positions at the start.</param>
    /// <param name="ActuatorsRotational">The rotational actuators' positions at the start.</param>
    /// <param name="BoardTimeout">How long the board probes before giving up.</param>
    private sealed record ProbePlan(ZProbe Probe, DigitalInput Input, Board Board, IReadOnlyList<ProbeStepper> Steppers,
        IImmutableList<Length?> ActuatorsLinear, IImmutableList<Angle?> ActuatorsRotational, Duration BoardTimeout);

    /// <summary>
    /// Timeout used when <see cref="Timeout"/> isn't set.
    /// </summary>
    public static readonly Duration DefaultTimeout = Duration.FromSeconds(60);

    /// <summary>
    /// How far Z is moved to find which way each stepper turns: 1 mm.
    /// </summary>
    private static readonly Length DirectionStep = Length.FromMillimeters(1);

    /// <inheritdoc />
    public string Description => $"Probe the bed with Z probe {ProbeId}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public bool IsResultPredictable => false;

    /// <inheritdoc />
    public Duration Timeout { get; init; } = DefaultTimeout;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Timeout <= Duration.Zero)
            return QueuedCommand.Error(this, "Timeout must be positive");

        Result<ProbePlan> plan = Plan(initialMachine);
        if (plan.IsError)
            return QueuedCommand.Error(this, plan.Exception.Message);

        ZProbe probe = plan.Value!.Probe;
        List<SchemaValue[]> steppers = [.. plan.Value.Steppers.Select(stepper => new SchemaValue[]
        {
            stepper.BoardStepper,
            (long)Math.Round(stepper.Speed * CurveFitter.SUBSTEPS_PER_MICROSTEP),
            (ulong)Math.Round(stepper.Acceleration * CurveFitter.SUBSTEPS_PER_MICROSTEP),
        })];
        Result<BoardMessage> message = BoardMessage.Encode(plan.Value.Board.CommunicatorId, nameof(CommandCode.PROBE),
            plan.Value.BoardTimeout, plan.Value.Input.Pin.BoardsPinId, plan.Value.Input.Inverted, plan.Value.Input.Debounce, SchemaValue.Group(steppers));

        List<string> tooFast = [.. plan.Value.Steppers
            .Where(stepper => Math.Abs(stepper.Speed) > stepper.Stepper.Limits.InstantStopSpeed)
            .Select(stepper => ((IActuator)stepper.Stepper).Name)];

        // The resultant machine can't be known until the probe triggers; Resolve provides it.
        QueuedCommand queued = tooFast.Count <= 0
            ? QueuedCommand.Success(this, initialMachine, initialMachine)
            : QueuedCommand.Warning(this,
                $"Probing moves {string.Join(", ", tooFast)} faster than its instant stop speed, so it may lose steps " +
                "when the probe stops it", initialMachine, initialMachine);
        return queued.WithMessages([message]);
    }

    /// <inheritdoc />
    /// <remarks><see cref="Constants.HOMING_ESTIMATE_SECONDS_PER_AXIS"/>, at most <see cref="Timeout"/>.</remarks>
    public Duration EstimateDuration(QueuedCommand queuedCommand, ThermalEstimate thermal)
    {
        Duration estimate = Duration.FromSeconds(Constants.HOMING_ESTIMATE_SECONDS_PER_AXIS);
        return estimate < Timeout ? estimate : Timeout;
    }

    /// <inheritdoc />
    public Result<MachineStatePredicted> Resolve(QueuedCommand queuedCommand, IReadOnlyDictionary<uint, CommandOutcome> outcomes)
    {
        MachineStatePredicted? initialMachine = queuedCommand.InitialMachine;
        if (initialMachine is null)
            return new ArgumentException($"{nameof(QueuedCommand.InitialMachine)} is required to resolve '{Description}'.");

        Result<ProbePlan> plan = Plan(initialMachine);
        if (plan.IsError)
            return plan.Exception;

        if (!outcomes.TryGetValue(plan.Value!.Board.CommunicatorId, out CommandOutcome? outcome) || outcome.Data.IsEmpty)
            return new InvalidDataException($"The board didn't report a result for '{Description}'.");
        Result<DecodedMessage> result = CommunicationSchema.DecodeResult(nameof(CommandCode.PROBE), outcome.Data.AsSpan());
        if (result.IsError)
            return new InvalidDataException($"The board's result for '{Description}' is invalid: {result.Exception.Message}");
        if (result.Value!["triggered"].Bits == 0)
            return new Exception($"Z probe '{plan.Value.Probe.Name}' didn't trigger.");

        // Each stepper's position at the trigger and where it stopped, from where it started.
        Dictionary<byte, (long TriggerSubsteps, long Microsteps)> reported = [];
        foreach (ImmutableArray<RawValue> entry in result.Value.Entries("steppers"))
            reported[(byte)entry[0].Bits] = ((long)entry[1].Bits, (long)entry[2].Bits);

        Length?[] triggerLinear = [.. plan.Value.ActuatorsLinear];
        Angle?[] triggerRotational = [.. plan.Value.ActuatorsRotational];
        Length?[] stopLinear = [.. plan.Value.ActuatorsLinear];
        Angle?[] stopRotational = [.. plan.Value.ActuatorsRotational];
        bool moved = false;
        foreach (ProbeStepper stepper in plan.Value.Steppers)
        {
            if (!reported.TryGetValue(stepper.BoardStepper, out (long TriggerSubsteps, long Microsteps) value))
                return new InvalidDataException($"The board's result for '{Description}' doesn't list stepper {stepper.BoardStepper}.");
            double perUnit = stepper.Stepper.MicrostepsPerUnit;
            double trigger = value.TriggerSubsteps / (perUnit * CurveFitter.SUBSTEPS_PER_MICROSTEP);
            double stop = value.Microsteps / perUnit;
            moved |= Math.Abs(value.TriggerSubsteps) >= CurveFitter.SUBSTEPS_PER_MICROSTEP;
            if (stepper.IsLinear)
            {
                triggerLinear[stepper.Index] += Length.FromMeters(trigger);
                stopLinear[stepper.Index] += Length.FromMeters(stop);
            }
            else
            {
                triggerRotational[stepper.Index] += Angle.FromRadians(trigger);
                stopRotational[stepper.Index] += Angle.FromRadians(stop);
            }
        }
        if (!moved)
            return new Exception($"Z probe '{plan.Value.Probe.Name}' was already triggered before probing moved.");

        CompositeKinematicSystem system = initialMachine.MotionSystem.CompositeKinematicSystem;
        Result<ProbeMeasurement> measurement = Measure(system, plan.Value.Probe, triggerLinear, triggerRotational);
        if (measurement.IsError)
            return measurement.Exception;

        Result<(IImmutableList<Length?> Linear, IImmutableList<Angle?> Rotational)> stopped =
            system.ForwardKinematics(stopLinear, stopRotational);
        if (stopped.IsError)
            return stopped.Exception;

        IImmutableDictionary<uint, AxisLinear> axesLinear = initialMachine.Entities.AxesLinear;
        for (int i = 0; i < system.AxisIdsLinear.Count; i++)
            if (axesLinear[system.AxisIdsLinear[i]].Pos is not null && stopped.Value.Linear[i] is Length position)
                axesLinear = axesLinear.SetItem(system.AxisIdsLinear[i], axesLinear[system.AxisIdsLinear[i]] with { Pos = position });
        IImmutableDictionary<uint, AxisRotational> axesRotational = initialMachine.Entities.AxesRotational;
        for (int i = 0; i < system.AxisIdsRotational.Count; i++)
            if (axesRotational[system.AxisIdsRotational[i]].Pos is not null && stopped.Value.Rotational[i] is Angle position)
                axesRotational = axesRotational.SetItem(system.AxisIdsRotational[i], axesRotational[system.AxisIdsRotational[i]] with { Pos = position });

        MachineStatePredicted probed = initialMachine.WithAxes(axesLinear, axesRotational);
        return probed with { ProbeMeasurements = probed.ProbeMeasurements.Add(measurement.Value!) };
    }

    /// <summary>
    /// Works out which steppers probing moves, how fast, and on which board.
    /// </summary>
    /// <param name="machine">The machine probing starts from.</param>
    /// <returns>The plan, or an error saying why the machine can't probe.</returns>
    private Result<ProbePlan> Plan(MachineStatePredicted machine)
    {
        if (!machine.Entities.ZProbes.TryGetValue(ProbeId, out ZProbe? probe))
            return new ArgumentException($"Z probe {ProbeId} doesn't exist in machine '{machine.Name}'.");
        Result<DigitalInput> input = machine.Entities.FindHomingInput(probe.Input, $"Z probe '{probe.Name}'");
        if (input.IsError)
            return input.Exception;
        if (!machine.Entities.Boards.TryGetValue(input.Value.Pin.BoardId, out Board? board))
            return new ArgumentException($"Board {input.Value.Pin.BoardId} of Z probe '{probe.Name}' doesn't exist in machine '{machine.Name}'.");

        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;
        int zIndex = system.AxisIdsLinear.IndexOf(probe.AxisIdZ);
        if (zIndex < 0)
            return new ArgumentException($"The Z axis of Z probe '{probe.Name}' isn't in the machine's kinematics.");
        AxisLinear zAxis = machine.Entities.AxesLinear[probe.AxisIdZ];
        if (zAxis.Pos is not Length z)
            return new ArgumentException($"Axis '{zAxis.Name}' must be homed before probing.");
        foreach (uint axisId in (uint[])[probe.AxisIdX, probe.AxisIdY])
            if (machine.Entities.AxesLinear[axisId].Pos is null)
                return new ArgumentException($"Axis '{machine.Entities.AxesLinear[axisId].Name}' must be homed before probing.");

        // Which way, and how much, each actuator moves for Z going down.
        IImmutableList<Length?> start = [.. system.GetAxesLinear(machine.Entities).Select(axis => axis.Pos)];
        IImmutableList<Angle?> startRotational = [.. system.GetAxesRotational(machine.Entities).Select(axis => axis.Pos)];
        Result<(IImmutableList<Length?> Linear, IImmutableList<Angle?> Rotational)> from = system.InverseKinematics(start, startRotational);
        if (from.IsError)
            return from.Exception;
        Result<(IImmutableList<Length?> Linear, IImmutableList<Angle?> Rotational)> to =
            system.InverseKinematics(start.SetItem(zIndex, z - DirectionStep), startRotational);
        if (to.IsError)
            return to.Exception;

        double perMeter = probe.Speed.MetersPerSecond / DirectionStep.Meters;
        double accelerationPerMeter = probe.Acceleration.MetersPerSecondSquared / DirectionStep.Meters;
        List<ProbeStepper> steppers = [];
        for (int i = 0; i < system.ActuatorsLinear.Count; i++)
            if (from.Value.Linear[i] is Length a && to.Value.Linear[i] is Length b && Math.Abs((b - a).Meters) > 1e-12)
            {
                Result<ProbeStepper> stepper = Stepper(probe, input.Value.Pin.BoardId, system.ActuatorsLinear[i], true, i, (b - a).Meters, perMeter, accelerationPerMeter);
                if (stepper.IsError)
                    return stepper.Exception;
                steppers.Add(stepper.Value!);
            }
        for (int i = 0; i < system.ActuatorsRotational.Count; i++)
            if (from.Value.Rotational[i] is Angle a && to.Value.Rotational[i] is Angle b && Math.Abs((b - a).Radians) > 1e-12)
            {
                Result<ProbeStepper> stepper = Stepper(probe, input.Value.Pin.BoardId, system.ActuatorsRotational[i], false, i, (b - a).Radians, perMeter, accelerationPerMeter);
                if (stepper.IsError)
                    return stepper.Exception;
                steppers.Add(stepper.Value!);
            }
        if (steppers.Count <= 0)
            return new ArgumentException($"Moving the Z axis of Z probe '{probe.Name}' moves no actuator.");

        // Give up once Z would pass its minimum: the travel there, plus the speed-up, plus a margin.
        double travel = Math.Max(0, (z - zAxis.PosMin).Meters);
        Duration boardTimeout = Duration.FromSeconds((travel / probe.Speed.MetersPerSecond) +
            (probe.Speed.MetersPerSecond / probe.Acceleration.MetersPerSecondSquared) + 0.5);
        if (boardTimeout > Timeout)
            boardTimeout = Timeout;

        return new ProbePlan(probe, input.Value, board, steppers, from.Value.Linear, from.Value.Rotational, boardTimeout);
    }

    /// <summary>
    /// Checks that an actuator probing moves can be driven by the probe's board, and works out its rates.
    /// </summary>
    /// <param name="probe">The probe.</param>
    /// <param name="boardId">The board of the probe's input pin.</param>
    /// <param name="actuator">The actuator.</param>
    /// <param name="isLinear">True if it is a linear actuator.</param>
    /// <param name="index">Its index among the system's linear or rotational actuators.</param>
    /// <param name="change">How far it moves (meters or radians) for Z going down <see cref="DirectionStep"/>.</param>
    /// <param name="speedPerMeter">The probe's speed divided by <see cref="DirectionStep"/>, per second.</param>
    /// <param name="accelerationPerMeter">The probe's acceleration divided by <see cref="DirectionStep"/>, per second squared.</param>
    /// <returns>The stepper, or an error if the probe's board doesn't drive it.</returns>
    private static Result<ProbeStepper> Stepper(ZProbe probe, uint boardId, IActuator actuator, bool isLinear, int index, double change,
        double speedPerMeter, double accelerationPerMeter)
    {
        if (actuator is not IStepper { BoardStepper: byte boardStepper } stepper)
            return new ArgumentException($"Actuator '{actuator.Name}' moves while probing but no board drives it.");
        if (actuator.BoardId != (int)boardId)
            return new ArgumentException($"Actuator '{actuator.Name}' moves while probing but isn't on the board of Z probe '{probe.Name}'. Probing across boards isn't supported yet.");
        double microsteps = change * stepper.MicrostepsPerUnit;
        return new ProbeStepper(isLinear, index, stepper, boardStepper, microsteps * speedPerMeter, Math.Abs(microsteps * accelerationPerMeter));
    }

    /// <summary>
    /// Turns the actuators' positions at the trigger into the bed's height under the probe.
    /// </summary>
    /// <param name="system">The kinematic system.</param>
    /// <param name="probe">The probe.</param>
    /// <param name="linear">The linear actuators' positions at the trigger.</param>
    /// <param name="rotational">The rotational actuators' positions at the trigger.</param>
    /// <returns>The measurement, or an error if the kinematics fail.</returns>
    private static Result<ProbeMeasurement> Measure(CompositeKinematicSystem system, ZProbe probe,
        IReadOnlyList<Length?> linear, IReadOnlyList<Angle?> rotational)
    {
        Result<(IImmutableList<Length?> Linear, IImmutableList<Angle?> Rotational)> logical = system.ForwardKinematics(linear, rotational);
        if (logical.IsError)
            return logical.Exception;
        Result<(IImmutableList<Length?> Linear, IImmutableList<Angle?> Rotational)> physical =
            system.ToPhysical(logical.Value.Linear, logical.Value.Rotational);
        if (physical.IsError)
            return physical.Exception;

        if (physical.Value.Linear[system.AxisIdsLinear.IndexOf(probe.AxisIdX)] is not Length x ||
            physical.Value.Linear[system.AxisIdsLinear.IndexOf(probe.AxisIdY)] is not Length y ||
            physical.Value.Linear[system.AxisIdsLinear.IndexOf(probe.AxisIdZ)] is not Length z)
            return new InvalidOperationException($"The position of Z probe '{probe.Name}' at the trigger is unknown.");

        return new ProbeMeasurement(probe.Id, x + probe.OffsetX, y + probe.OffsetY, z - probe.ZOffset);
    }
}
