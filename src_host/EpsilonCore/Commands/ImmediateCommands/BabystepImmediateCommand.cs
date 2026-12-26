using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Motion;
using EpsilonCore.Units;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.ImmediateCommands;

/// <summary>
/// Shifts one actuator by a small amount while the machine is running, for example to adjust the first layer height
/// during a print. The board applies the offset on top of whatever it is running, so already planned commands don't
/// change. The total offset is recorded in <see cref="LiveAdjustments"/>.
///
/// The actuator must be an <see cref="IStepper"/> driven by a board: <c>BABYSTEP</c> moves its board stepper by whole
/// microsteps, the change in the rounded total offset, so rounding never builds up. The board ramps them at the
/// stepper's <see cref="StepperLimits.BabystepSpeed"/> and <see cref="StepperLimits.BabystepAcceleration"/>.
/// </summary>
public record BabystepImmediateCommand : ILiveAdjustmentCommand
{
    /// <summary>
    /// Id of the actuator to shift.
    /// </summary>
    public uint ActuatorId { get; }

    /// <summary>
    /// True if <see cref="ActuatorId"/> is a linear actuator, false if it is rotational.
    /// </summary>
    public bool IsLinear { get; }

    /// <summary>
    /// Offset for a linear actuator.
    /// </summary>
    public Length OffsetLinear { get; }

    /// <summary>
    /// Offset for a rotational actuator.
    /// </summary>
    public Angle OffsetRotational { get; }

    /// <inheritdoc />
    public string Description { get; }

    /// <inheritdoc />
    public ImmediateHostAction HostAction => ImmediateHostAction.None;

    /// <summary>
    /// Creates a babystep. Use <see cref="Linear"/> or <see cref="Rotational"/>.
    /// </summary>
    /// <param name="actuatorId">Id of the actuator to shift.</param>
    /// <param name="isLinear">True if the actuator is linear, false if rotational.</param>
    /// <param name="offsetLinear">Offset for a linear actuator.</param>
    /// <param name="offsetRotational">Offset for a rotational actuator.</param>
    private BabystepImmediateCommand(uint actuatorId, bool isLinear, Length offsetLinear, Angle offsetRotational)
    {
        ActuatorId = actuatorId;
        IsLinear = isLinear;
        OffsetLinear = offsetLinear;
        OffsetRotational = offsetRotational;
        Description = isLinear
            ? $"Babystep linear actuator {actuatorId} by {offsetLinear}"
            : $"Babystep rotational actuator {actuatorId} by {offsetRotational}";
    }

    /// <summary>
    /// Babystep a linear actuator.
    /// </summary>
    /// <param name="actuatorLinearId">Id of the linear actuator.</param>
    /// <param name="offset">How far to shift the actuator.</param>
    /// <returns>The babystep command.</returns>
    public static BabystepImmediateCommand Linear(uint actuatorLinearId, Length offset) =>
        new(actuatorLinearId, true, offset, Angle.Zero);

    /// <summary>
    /// Babystep a rotational actuator.
    /// </summary>
    /// <param name="actuatorRotationalId">Id of the rotational actuator.</param>
    /// <param name="offset">How far to shift the actuator.</param>
    /// <returns>The babystep command.</returns>
    public static BabystepImmediateCommand Rotational(uint actuatorRotationalId, Angle offset) =>
        new(actuatorRotationalId, false, Length.Zero, offset);

    /// <inheritdoc />
    /// <remarks>No message if the offset doesn't change the rounded microstep; it is still recorded.</remarks>
    public Result<IImmutableList<BoardMessage>> CreateMessages(ImmediateCommandContext context)
    {
        Result<(Board Board, IStepper Stepper)> found = FindStepper(context);
        if (found.IsError)
            return found.Exception!;
        (Board board, IStepper stepper) = found.Value;

        // In metres or radians, the units of IStepper.MicrostepsPerUnit.
        double before = IsLinear
            ? context.LiveAdjustments?.ActuatorOffsetsLinear.GetValueOrDefault(ActuatorId).Meters ?? 0
            : context.LiveAdjustments?.ActuatorOffsetsRotational.GetValueOrDefault(ActuatorId).Radians ?? 0;
        double after = before + (IsLinear ? OffsetLinear.Meters : OffsetRotational.Radians);
        long microsteps = (long)Math.Round(after * stepper.MicrostepsPerUnit) - (long)Math.Round(before * stepper.MicrostepsPerUnit);
        if (microsteps == 0)
            return ImmutableList<BoardMessage>.Empty;

        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.BABYSTEP),
            stepper.BoardStepper!.Value, microsteps);
        if (message.IsError)
            return message.Exception!;

        return ImmutableList.Create(message.Value!);
    }

    /// <summary>
    /// Finds the stepper to babystep and its board.
    /// </summary>
    /// <param name="context">The current machine and its communicators.</param>
    /// <returns>The board and the stepper, or an error if the actuator or its board doesn't exist or no board drives
    /// it.</returns>
    private Result<(Board Board, IStepper Stepper)> FindStepper(ImmediateCommandContext context)
    {
        IActuator? actuator = IsLinear
            ? context.CurrentMachine.Entities.ActuatorsLinear.GetValueOrDefault(ActuatorId)
            : context.CurrentMachine.Entities.ActuatorsRotational.GetValueOrDefault(ActuatorId);

        if (actuator is null)
            return new ArgumentException($"{(IsLinear ? "Linear" : "Rotational")} actuator {ActuatorId} doesn't exist in machine '{context.CurrentMachine.Name}'.");

        if (actuator.BoardId < 0 || !context.CurrentMachine.Entities.Boards.TryGetValue((uint)actuator.BoardId, out Board? board))
            return new ArgumentException($"Board {actuator.BoardId} of actuator '{actuator.Name}' doesn't exist in machine '{context.CurrentMachine.Name}'.");

        if (actuator is not IStepper { BoardStepper: not null } stepper)
            return new ArgumentException($"Actuator '{actuator.Name}' can't be babystepped: no board drives it as a stepper.");

        return (board, stepper);
    }

    /// <inheritdoc />
    public void ApplyTo(LiveAdjustments liveAdjustments)
    {
        if (IsLinear)
            liveAdjustments.AddOffset(ActuatorId, OffsetLinear);
        else
            liveAdjustments.AddOffset(ActuatorId, OffsetRotational);
    }
}
