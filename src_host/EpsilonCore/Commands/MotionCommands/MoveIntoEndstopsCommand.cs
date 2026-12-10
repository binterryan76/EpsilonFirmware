using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Communication;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Planning;
using EpsilonCore.Units;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.MotionCommands;

/// <summary>
/// Command to move actuators until they hit the given endstops (homing).
/// This is an <see cref="IConditionalCommand"/>: it finishes when every endstop has triggered, which can't be predicted,
/// and the commands after it aren't planned until the boards report back.
///
/// Endstop to actuator mapping: endstop set <c>i</c> of the <see cref="CompositeKinematicSystem.EndstopSets"/>
/// homes actuator <c>i</c>, counting the composite kinematic system's linear actuators first and then its rotational
/// actuators. A min endstop moves the actuator in the negative direction at its homing speed, a max endstop in the
/// positive direction. Each endstop and its actuator must be on the same board, and an actuator is homed by at most
/// one of the endstops.
///
/// The board drives each actuator that is an <see cref="IStepper"/> with a <see cref="IStepper.BoardStepper"/>: it
/// speeds up from rest at the actuator's maximum acceleration to its homing speed and keeps going until the endstop
/// triggers (it reads triggered for the endstop's <see cref="Endstop.Debounce"/> without a break), then stops at once
/// (so the homing speed should be at most the stepper's instant stop speed, or a warning
/// is given). Other actuators aren't moved; the board only waits for their endstops.
///
/// When the command resolves, each homed endstop is marked activated and axis <c>i</c> (linear axes first, then rotational)
/// is set to its <see cref="AxisLinear.PosAtMinEndstop"/> / <see cref="AxisLinear.PosAtMaxEndstop"/>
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
    private record HomingEntry(Endstop Endstop, int EndstopSetIndex, bool IsMinEndstop, IActuator Actuator, Board Board);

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
                    endstops.Add([entry.Endstop.Pin.BoardsPinId, entry.Endstop.Inverted, entry.Endstop.Debounce, boardStepper,
                        (long)Math.Round((entry.IsMinEndstop ? -speed : speed) * CurveFitter.SUBSTEPS_PER_MICROSTEP),
                        (ulong)Math.Round(acceleration * CurveFitter.SUBSTEPS_PER_MICROSTEP)]);
                }
                else
                    endstops.Add([entry.Endstop.Pin.BoardsPinId, entry.Endstop.Inverted, entry.Endstop.Debounce, NO_STEPPER, 0L, 0UL]);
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
        List<IActuator> actuators = [.. kinematicSystem.ActuatorsLinear, .. kinematicSystem.ActuatorsRotational];

        List<HomingEntry> entries = [];
        foreach (uint endstopId in EndstopIdsToHomeTo.Distinct())
        {
            if (!machine.Entities.Endstops.TryGetValue(endstopId, out Endstop? endstop))
                return new ArgumentException($"Endstop {endstopId} doesn't exist in machine '{machine.Name}'.");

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

            if (setIndex >= actuators.Count)
                return new ArgumentException($"Endstop '{endstop.Name}' is in endstop set {setIndex} but the kinematic system only has {actuators.Count} actuators.");

            IActuator actuator = actuators[setIndex];
            bool isMinEndstop = kinematicSystem.EndstopSets[setIndex].MinEndstopId == endstopId;

            if (!machine.Entities.Boards.TryGetValue(endstop.Pin.BoardId, out Board? board))
                return new ArgumentException($"Board {endstop.Pin.BoardId} of endstop '{endstop.Name}' doesn't exist in machine '{machine.Name}'.");

            if (actuator.BoardId != (int)endstop.Pin.BoardId)
                return new ArgumentException($"Endstop '{endstop.Name}' is on board {endstop.Pin.BoardId} but actuator '{actuator.Name}' is on board {actuator.BoardId}. Homing across boards isn't supported yet.");

            if (entries.Any(other => other.EndstopSetIndex == setIndex))
                return new ArgumentException($"Actuator '{actuator.Name}' can only be homed to one endstop at a time.");

            entries.Add(new HomingEntry(endstop, setIndex, isMinEndstop, actuator, board));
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
        IImmutableDictionary<uint, AxisLinear> axesLinear = initialMachine.Entities.AxesLinear;
        IImmutableDictionary<uint, AxisRotational> axesRotational = initialMachine.Entities.AxesRotational;

        foreach (HomingEntry entry in entries.Value)
        {
            if (!triggeredPins.Contains((entry.Board.CommunicatorId, entry.Endstop.Pin.BoardsPinId)))
                return new Exception($"Endstop '{entry.Endstop.Name}' didn't trigger.");

            endstops = endstops.SetItem(entry.Endstop.Id, entry.Endstop with { Activated = true });

            int linearCount = kinematicSystem.AxisIdsLinear.Count;
            if (entry.EndstopSetIndex < linearCount)
            {
                uint axisId = kinematicSystem.AxisIdsLinear[entry.EndstopSetIndex];
                if (axesLinear.TryGetValue(axisId, out AxisLinear? axis))
                    axesLinear = axesLinear.SetItem(axisId, axis with
                    {
                        Pos = entry.IsMinEndstop ? axis.PosAtMinEndstop : axis.PosAtMaxEndstop
                    });
            }
            else if (entry.EndstopSetIndex - linearCount < kinematicSystem.AxisIdsRotational.Count)
            {
                uint axisId = kinematicSystem.AxisIdsRotational[entry.EndstopSetIndex - linearCount];
                if (axesRotational.TryGetValue(axisId, out AxisRotational? axis))
                    axesRotational = axesRotational.SetItem(axisId, axis with
                    {
                        Pos = entry.IsMinEndstop ? axis.PosAtMinEndstop : axis.PosAtMaxEndstop
                    });
            }
        }

        MachineStatePredicted homedMachine = initialMachine.WithAxes(axesLinear, axesRotational);
        return homedMachine with { Entities = homedMachine.Entities with { Endstops = endstops } };
    }
}
