using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Planning;
using EpsilonCore.Units;
using EpsilonMotion;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.MotionCommands;

/// <summary>
/// Command to move actuators until they hit the given endstops (homing).
/// This is an <see cref="IConditionalCommand"/>: it finishes when every endstop has triggered, which can't be predicted,
/// and the commands after it aren't planned until the boards report back.
///
/// Endstop to actuator mapping: each of the <see cref="CompositeKinematicSystem.EndstopSets"/> homes the actuator and
/// axis of its <see cref="CompositeKinematicSystem.EndstopTargets"/> entry: set <c>i</c> of a kinematics homes that
/// kinematics' actuator <c>i</c> and axis <c>i</c>, counting its linear ones first. A min endstop moves the actuator
/// in the negative direction at its homing speed, a max endstop in the positive direction. Each endstop and its actuator must be on the same board, and an actuator is homed by at most
/// one of the endstops.
///
/// The board drives each actuator that is an <see cref="IStepper"/> with a <see cref="IStepper.BoardStepper"/>: it
/// speeds up from rest at the actuator's maximum acceleration to its homing speed and keeps going until the endstop
/// triggers (it reads triggered for its input's <see cref="DigitalInput.Debounce"/> without a break), then stops at once
/// (so the homing speed should be at most the stepper's instant stop speed, or a warning
/// is given). Other actuators aren't moved; the board only waits for their endstops.
///
/// When the command resolves, each homed endstop is marked activated and its target axis is set to its <see cref="AxisLinear.PosAtMinEndstop"/> / <see cref="AxisLinear.PosAtMaxEndstop"/>
/// (or its rotational equivalent). If that position isn't defined the axis is left unhomed, and a separate command
/// is needed to set its true position.
///
/// Each board gets one <c>MOVE_INTO_ENDSTOPS</c> with its endstops, their board steppers and their signed speeds and
/// accelerations in substeps. Its result says which endstops triggered and how far each stepper moved, which the
/// I/O thread adds to its stepper counts (see <see cref="StepperPositions.TrackHoming"/>).
/// </summary>
/// <param name="EndstopIdsToHomeTo">Ids of the endstops to move into.</param>
/// <param name="LineNumber">Optional line number for commands that come from a program.</param>
public record MoveIntoEndstopsCommand(
    IImmutableList<uint> EndstopIdsToHomeTo,
    uint? LineNumber = null)
    : IConditionalCommand
{
    /// <summary>
    /// One endstop to home and the actuator it stops.
    /// </summary>
    /// <param name="Endstop">The endstop.</param>
    /// <param name="Input">The digital input it reads.</param>
    /// <param name="EndstopSetIndex">Its <see cref="EndstopSet"/>'s index in the kinematics.</param>
    /// <param name="IsMinEndstop">True if it is its set's min endstop.</param>
    /// <param name="Actuator">The actuator it homes.</param>
    /// <param name="Board">The board of its input's pin.</param>
    private record HomingEntry(Endstop Endstop, DigitalInput Input, int EndstopSetIndex, bool IsMinEndstop, IActuator Actuator, Board Board);

    /// <summary>
    /// <c>MOVE_INTO_ENDSTOPS</c>'s stepper for an actuator the board doesn't drive.
    /// </summary>
    public const byte NO_STEPPER = 255;

    /// <summary>
    /// Timeout used when <see cref="Timeout"/> isn't set.
    /// </summary>
    public static readonly Duration DefaultTimeout = Duration.FromSeconds(60);

    /// <inheritdoc />
    public string Description { get; } =
        $"Moves machine into endstops [{string.Join(", ", EndstopIdsToHomeTo)}]";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public bool IsResultPredictable => false;

    /// <inheritdoc />
    public Duration Timeout { get; init; } = DefaultTimeout;

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Thrown if an actuator is neither an <see cref="IActuatorLinear"/> nor an <see cref="IActuatorRotational"/>.</exception>
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        Result<List<HomingEntry>> entries = GetHomingEntries(initialMachine);
        if (entries.IsError)
            return QueuedCommand.Error(this, entries.Exception.Message);

        if (Timeout <= Duration.Zero)
            return QueuedCommand.Error(this, "Timeout must be positive");

        List<Result<BoardMessage>> messages = [];
        List<string> tooFast = [];
        foreach (IGrouping<uint, HomingEntry> boardEntries in entries.Value.GroupBy(entry => entry.Board.Id))
        {
            Board board = boardEntries.First().Board;
            List<SchemaValue[]> endstops = [];
            foreach (HomingEntry entry in boardEntries)
            {
                (double speed, double acceleration) = HomingRates(entry.Actuator);
                if (entry.Actuator is IStepper { BoardStepper: byte boardStepper } stepper)
                {
                    if (speed > stepper.Limits.InstantStopSpeed)
                        tooFast.Add(entry.Actuator.Name);
                    endstops.Add([entry.Input.Pin.BoardsPinId, entry.Input.Inverted, entry.Input.Debounce, boardStepper,
                        (long)Math.Round((entry.IsMinEndstop ? -speed : speed) * CurveFitter.SUBSTEPS_PER_MICROSTEP),
                        (ulong)Math.Round(acceleration * CurveFitter.SUBSTEPS_PER_MICROSTEP)]);
                }
                else
                    endstops.Add([entry.Input.Pin.BoardsPinId, entry.Input.Inverted, entry.Input.Debounce, NO_STEPPER, 0L, 0UL]);
            }
            messages.Add(BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.MOVE_INTO_ENDSTOPS), Timeout,
                SchemaValue.Group(endstops)));
        }

        // The resultant machine can't be known until the endstops trigger, so the initial machine is used as a placeholder.
        // The engine won't plan anything after this command until Resolve provides the real machine.
        QueuedCommand queued = tooFast.Count <= 0
            ? QueuedCommand.Success(this, initialMachine, initialMachine)
            : QueuedCommand.Warning(this,
                $"The homing speed of {string.Join(", ", tooFast)} is above its instant stop speed, so it may lose steps " +
                "when its endstop stops it", initialMachine, initialMachine);
        return queued.WithMessages(messages);
    }

    /// <summary>
    /// An actuator's homing speed and acceleration in microsteps: its <c>HomingSpeed</c> and <c>MaxAcceleration</c>
    /// times <see cref="IStepper.MicrostepsPerUnit"/>.
    /// </summary>
    /// <param name="actuator">The actuator.</param>
    /// <returns>Microsteps per second and per second squared, both positive; zeros if it isn't an <see cref="IStepper"/>.</returns>
    /// <exception cref="NotSupportedException">Thrown if the actuator is neither an <see cref="IActuatorLinear"/> nor an <see cref="IActuatorRotational"/>.</exception>
    private static (double Speed, double Acceleration) HomingRates(IActuator actuator)
    {
        if (actuator is not IStepper stepper)
            return (0, 0);
        return actuator switch
        {
            IActuatorLinear linear => (linear.HomingSpeed.MetersPerSecond * stepper.MicrostepsPerUnit,
                linear.MaxAcceleration.MetersPerSecondSquared * stepper.MicrostepsPerUnit),
            IActuatorRotational rotational => (rotational.HomingSpeed.RadiansPerSecond * stepper.MicrostepsPerUnit,
                rotational.MaxAcceleration.RadiansPerSecondSquared * stepper.MicrostepsPerUnit),
            _ => throw new NotSupportedException($"Unsupported actuator type {actuator.GetType().Name}."),
        };
    }

    /// <summary>
    /// Works out which actuator, direction and board each endstop homes, or returns an error if the endstops can't be homed.
    /// </summary>
    /// <param name="machine">The machine to home.</param>
    /// <returns>One entry per endstop, or an error.</returns>
    private Result<List<HomingEntry>> GetHomingEntries(MachineStatePredicted machine)
    {
        if (EndstopIdsToHomeTo.Count <= 0)
            return new ArgumentException("No endstops were given to move into.");

        CompositeKinematicSystem kinematicSystem = machine.MotionSystem.CompositeKinematicSystem;
        List<HomingEntry> entries = [];
        foreach (uint endstopId in EndstopIdsToHomeTo.Distinct())
        {
            if (!machine.Entities.Endstops.TryGetValue(endstopId, out Endstop? endstop))
                return new ArgumentException($"Endstop {endstopId} doesn't exist in machine '{machine.Name}'.");
            Result<DigitalInput> input = machine.Entities.FindHomingInput(endstop.Input, $"endstop '{endstop.Name}'");
            if (input.IsError)
                return input.Exception;
            IPin pin = input.Value.Pin;

            int setIndex = -1;
            for (int i = 0; i < kinematicSystem.EndstopSets.Count; i++)
            {
                EndstopSet set = kinematicSystem.EndstopSets[i];
                if (set.MinEndstopId == endstopId || set.MaxEndstopId == endstopId)
                {
                    setIndex = i;
                    break;
                }
            }

            if (setIndex < 0)
                return new ArgumentException($"Endstop '{endstop.Name}' isn't part of the kinematic system of machine '{machine.Name}'.");

            EndstopTarget target = kinematicSystem.EndstopTargets[setIndex];
            IActuator actuator = target.ActuatorIsLinear
                ? kinematicSystem.ActuatorsLinear[target.ActuatorIndex]
                : kinematicSystem.ActuatorsRotational[target.ActuatorIndex];
            bool isMinEndstop = kinematicSystem.EndstopSets[setIndex].MinEndstopId == endstopId;

            if (!machine.Entities.Boards.TryGetValue(pin.BoardId, out Board? board))
                return new ArgumentException($"Board {pin.BoardId} of endstop '{endstop.Name}' doesn't exist in machine '{machine.Name}'.");

            if (actuator.BoardId != (int)pin.BoardId)
                return new ArgumentException($"Endstop '{endstop.Name}' is on board {pin.BoardId} but actuator '{actuator.Name}' is on board {actuator.BoardId}. Homing across boards isn't supported yet.");

            if (entries.Any(other => other.EndstopSetIndex == setIndex))
                return new ArgumentException($"Actuator '{actuator.Name}' can only be homed to one endstop at a time.");

            entries.Add(new HomingEntry(endstop, input.Value, setIndex, isMinEndstop, actuator, board));
        }

        return entries;
    }

    /// <inheritdoc />
    /// <remarks><see cref="Constants.HOMING_ESTIMATE_SECONDS_PER_AXIS"/> per endstop, at most <see cref="Timeout"/>.</remarks>
    public Duration EstimateDuration(QueuedCommand queuedCommand, ThermalEstimate thermal)
    {
        Duration estimate = Duration.FromSeconds(Constants.HOMING_ESTIMATE_SECONDS_PER_AXIS * EndstopIdsToHomeTo.Count);
        return estimate < Timeout ? estimate : Timeout;
    }

    /// <inheritdoc />
    public Result<MachineStatePredicted> Resolve(QueuedCommand queuedCommand, IReadOnlyDictionary<uint, CommandOutcome> outcomes)
    {
        MachineStatePredicted? initialMachine = queuedCommand.InitialMachine;
        if (initialMachine is null)
            return new ArgumentException($"{nameof(QueuedCommand.InitialMachine)} is required to resolve '{Description}'.");

        Result<List<HomingEntry>> entries = GetHomingEntries(initialMachine);
        if (entries.IsError)
            return entries.Exception;

        // Read which endstop pins triggered on each board.
        HashSet<(uint CommunicatorId, byte PinId)> triggeredPins = [];
        foreach ((uint communicatorId, CommandOutcome outcome) in outcomes)
        {
            if (outcome.Data.IsEmpty)
                continue;

            Result<DecodedMessage> result = CommunicationSchema.DecodeResult(nameof(CommandCode.MOVE_INTO_ENDSTOPS), outcome.Data.AsSpan());
            if (result.IsError)
                return new InvalidDataException($"The board's result for '{Description}' is invalid: {result.Exception.Message}");
            foreach (ImmutableArray<RawValue> endstop in result.Value.Entries("endstops"))
                if (endstop[1].Bits != 0)
                    triggeredPins.Add((communicatorId, (byte)endstop[0].Bits));
        }

        CompositeKinematicSystem kinematicSystem = initialMachine.MotionSystem.CompositeKinematicSystem;
        IImmutableDictionary<uint, Endstop> endstops = initialMachine.Entities.Endstops;

        // Endstop positions are physical: work in physical positions, then turn them back into logical ones through
        // the compensations (a bed mesh).
        Result<(IImmutableList<Length?> Linear, IImmutableList<Angle?> Rotational)> physical = kinematicSystem.ToPhysical(
            [.. kinematicSystem.GetAxesLinear(initialMachine.Entities).Select(axis => axis.Pos)],
            [.. kinematicSystem.GetAxesRotational(initialMachine.Entities).Select(axis => axis.Pos)]);
        if (physical.IsError)
            return physical.Exception;
        IImmutableList<Length?> positionsLinear = physical.Value.Linear;
        IImmutableList<Angle?> positionsRotational = physical.Value.Rotational;

        foreach (HomingEntry entry in entries.Value)
        {
            if (!triggeredPins.Contains((entry.Board.CommunicatorId, entry.Input.Pin.BoardsPinId)))
                return new Exception($"Endstop '{entry.Endstop.Name}' didn't trigger.");

            endstops = endstops.SetItem(entry.Endstop.Id, entry.Endstop with { Activated = true });

            EndstopTarget target = kinematicSystem.EndstopTargets[entry.EndstopSetIndex];
            if (target.AxisIsLinear)
            {
                AxisLinear axis = initialMachine.Entities.AxesLinear[kinematicSystem.AxisIdsLinear[target.AxisIndex]];
                positionsLinear = positionsLinear.SetItem(target.AxisIndex,
                    entry.IsMinEndstop ? axis.PosAtMinEndstop : axis.PosAtMaxEndstop);
            }
            else
            {
                AxisRotational axis = initialMachine.Entities.AxesRotational[kinematicSystem.AxisIdsRotational[target.AxisIndex]];
                positionsRotational = positionsRotational.SetItem(target.AxisIndex,
                    entry.IsMinEndstop ? axis.PosAtMinEndstop : axis.PosAtMaxEndstop);
            }
        }

        Result<(IImmutableList<Length?> Linear, IImmutableList<Angle?> Rotational)> logical =
            kinematicSystem.ToLogical(positionsLinear, positionsRotational);
        if (logical.IsError)
            return logical.Exception;

        IImmutableDictionary<uint, AxisLinear> axesLinear = initialMachine.Entities.AxesLinear;
        for (int i = 0; i < kinematicSystem.AxisIdsLinear.Count; i++)
        {
            uint axisId = kinematicSystem.AxisIdsLinear[i];
            axesLinear = axesLinear.SetItem(axisId, axesLinear[axisId] with { Pos = logical.Value.Linear[i] });
        }
        IImmutableDictionary<uint, AxisRotational> axesRotational = initialMachine.Entities.AxesRotational;
        for (int i = 0; i < kinematicSystem.AxisIdsRotational.Count; i++)
        {
            uint axisId = kinematicSystem.AxisIdsRotational[i];
            axesRotational = axesRotational.SetItem(axisId, axesRotational[axisId] with { Pos = logical.Value.Rotational[i] });
        }

        MachineStatePredicted homedMachine = initialMachine.WithAxes(axesLinear, axesRotational);
        return homedMachine with { Entities = homedMachine.Entities with { Endstops = endstops } };
    }
}
