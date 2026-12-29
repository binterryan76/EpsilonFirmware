using EpsilonCore.Boards;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Thermal;
using EpsilonCore.Units;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.ImmediateCommands;

/// <summary>
/// Sets the user's speed factor S, which multiplies every move's requested speed (1 is the programmed speed).
/// It takes effect at once: moves already sent, or starting within <see cref="Constants.FROZEN_WINDOW_SECONDS"/>, are
/// frozen and slowed by the boards' virtual clock (k = min(1, S / m), where m is the factor they were planned at);
/// every other move is planned again at S, and k returns to 1 where the first of them starts. Speeding up therefore
/// takes effect after the frozen window, and slowing down at once. Moves are still limited by their actuators.
/// </summary>
/// <param name="Factor">The new speed factor, from <see cref="Constants.MIN_SPEED_FACTOR"/> to
/// <see cref="Constants.MAX_SPEED_FACTOR"/>.</param>
public record SetSpeedFactorImmediateCommand(double Factor) : IImmediateCommand
{
    /// <inheritdoc />
    public string Description => $"Set speed factor to {Factor:P0}";

    /// <inheritdoc />
    public ImmediateHostAction HostAction => ImmediateHostAction.SetSpeedFactor;

    /// <summary>
    /// Checks the factor. The messages that change the boards' virtual clock depend on what has been sent, so they are
    /// created on the engine's I/O thread (with <see cref="CreateTimeScaleMessage"/>).
    /// </summary>
    /// <param name="context">The machine and its communicators.</param>
    /// <returns>No messages, or an error if the factor is out of range.</returns>
    public Result<IImmutableList<BoardMessage>> CreateMessages(ImmediateCommandContext context)
    {
        Result valid = CheckFactor();
        return valid.IsError ? valid.Exception! : ImmutableList<BoardMessage>.Empty;
    }

    /// <summary>
    /// Creates the message that changes one board's virtual clock rate (k), used immediately
    /// (<see cref="CommandCode.SET_TIME_SCALE_NOW"/>) or queued (<see cref="CommandCode.SET_TIME_SCALE"/>).
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="commandCode">Which of the two messages to use.</param>
    /// <param name="timeScale">The new rate k.</param>
    /// <param name="atBoardTick">For the immediate message: the board tick at which every board starts ramping, or 0
    /// for as soon as it arrives. Not sent with the queued message, which starts where it is scheduled.</param>
    /// <returns>The message, or an error.</returns>
    internal static Result<BoardMessage> CreateTimeScaleMessage(Board board, CommandCode commandCode, double timeScale, ulong atBoardTick = 0)
    {
        return commandCode == CommandCode.SET_TIME_SCALE_NOW
            ? BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.SET_TIME_SCALE_NOW),
                timeScale, Constants.TIME_SCALE_RAMP_PER_SECOND, atBoardTick)
            : BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.SET_TIME_SCALE),
                timeScale, Constants.TIME_SCALE_RAMP_PER_SECOND);
    }

    /// <summary>
    /// Checks that the factor is within <see cref="Constants.MIN_SPEED_FACTOR"/> to <see cref="Constants.MAX_SPEED_FACTOR"/>.
    /// </summary>
    /// <returns>Success, or an error if it isn't.</returns>
    private Result CheckFactor()
    {
        if (!double.IsFinite(Factor) || Factor < Constants.MIN_SPEED_FACTOR || Factor > Constants.MAX_SPEED_FACTOR)
            return new ArgumentOutOfRangeException(nameof(Factor),
                $"The speed factor must be from {Constants.MIN_SPEED_FACTOR:P0} to {Constants.MAX_SPEED_FACTOR:P0} but was {Factor:P0}.");
        return Result.Success;
    }

}

/// <summary>
/// Sets a heater's temperature offset, replacing its previous one. While the heater is activated the board adds it to
/// its temperature controller's target and to wait-for-temperature ranges, clamped to the controller's
/// <see cref="TempController.MaxTargetTemp"/>, so later target changes keep the offset. Zero removes it.
/// </summary>
/// <param name="HeaterId">Id of the heater.</param>
/// <param name="Offset">The offset.</param>
public record SetTemperatureOffsetImmediateCommand(uint HeaterId, TemperatureDelta Offset) : ILiveAdjustmentCommand
{
    /// <inheritdoc />
    public string Description => $"Set heater {HeaterId} temperature offset to {Offset}";

    /// <inheritdoc />
    public ImmediateHostAction HostAction => ImmediateHostAction.None;

    /// <summary>
    /// Creates one message for each temperature controller that uses the heater: the controller id, the offset and the
    /// controller's maximum target.
    /// </summary>
    /// <param name="context">The machine and its communicators.</param>
    /// <returns>The messages, or an error if the heater doesn't exist or no temperature controller uses it.</returns>
    public Result<IImmutableList<BoardMessage>> CreateMessages(ImmediateCommandContext context)
    {
        Result<List<(uint ControllerId, TempController Controller, Board Board)>> controllers = FindControllers(context.CurrentMachine);
        if (controllers.IsError)
            return controllers.Exception!;

        List<BoardMessage> messages = [];
        foreach ((uint controllerId, TempController controller, Board board) in controllers.Value!)
        {
            Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.SET_TEMPERATURE_OFFSET),
                controllerId, Offset, controller.MaxTargetTemp);
            if (message.IsError)
                return message.Exception!;
            messages.Add(message.Value!);
        }

        return ImmutableList.CreateRange(messages);
    }

    /// <summary>
    /// Finds the temperature controllers that use the heater, and their boards.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>Each controller's id, the controller and its board, or an error if the heater or a board doesn't
    /// exist, or no temperature controller uses the heater.</returns>
    private Result<List<(uint ControllerId, TempController Controller, Board Board)>> FindControllers(MachineStatePredicted machine)
    {
        if (!machine.Entities.Heaters.TryGetValue(HeaterId, out Heater? heater))
            return new ArgumentException($"Heater {HeaterId} doesn't exist in machine '{machine.Name}'.");

        List<(uint ControllerId, TempController Controller, Board Board)> controllers = [];
        foreach ((uint controllerId, TempController controller) in machine.Entities.TempControllers)
        {
            if (controller.HeaterId != HeaterId)
                continue;
            if (!machine.Entities.Boards.TryGetValue(controller.BoardId, out Board? board))
                return new ArgumentException($"Board {controller.BoardId} of temperature controller '{controller.Name}' doesn't exist in machine '{machine.Name}'.");
            controllers.Add((controllerId, controller, board));
        }

        if (controllers.Count <= 0)
            return new ArgumentException($"Heater '{heater.Name}' isn't used by any temperature controller.");
        return controllers;
    }

    /// <inheritdoc />
    public void ApplyTo(LiveAdjustments liveAdjustments) => liveAdjustments.SetTemperatureOffset(HeaterId, Offset);
}

/// <summary>
/// Sets an output <see cref="IoDevice"/> (a <see cref="DigitalOutput"/> or an <see cref="AnalogOutput"/>, such as a fan
/// or an LED) at once. Its pin must have been added with <see cref="SetupCommands.AddPinCommand"/>'s
/// <c>LiveAdjustable</c> flag. Queued commands that write the pin later still take effect: the last write when it runs
/// wins.
/// </summary>
/// <param name="Output">Key of the output device.</param>
/// <param name="Value">How far on the device is, from 0 to 1: 0 (off) or 1 (on) for a digital output, a duty cycle for
/// an analog one. A <see cref="DigitalOutput.Inverted"/> output's pin is driven low for 1.</param>
public record SetPinOutputImmediateCommand(IoDeviceKey Output, double Value) : IImmediateCommand
{
    /// <inheritdoc />
    public string Description => $"Set {Output} to {Value}";

    /// <inheritdoc />
    public ImmediateHostAction HostAction => ImmediateHostAction.None;

    /// <summary>
    /// Creates the message: the board's pin id and the pin's value.
    /// </summary>
    /// <param name="context">The machine and its communicators.</param>
    /// <returns>The message, or an error if the device doesn't exist, isn't an output, its pin isn't live adjustable
    /// or the value is out of range.</returns>
    public Result<IImmutableList<BoardMessage>> CreateMessages(ImmediateCommandContext context)
    {
        Result<(IPin Pin, Board Board, double PinValue)> target = FindTarget(context.CurrentMachine);
        if (target.IsError)
            return target.Exception!;

        Result<BoardMessage> message = BoardMessage.Encode(target.Value.Board.CommunicatorId, nameof(CommandCode.SET_PIN_OUTPUT),
            target.Value.Pin.BoardsPinId, target.Value.PinValue);
        if (message.IsError)
            return message.Exception!;
        return ImmutableList.Create(message.Value!);
    }

    /// <summary>
    /// Finds the device's pin and board, and checks the value.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The pin, its board and the value to drive it with, or an error if the device doesn't exist, isn't an
    /// output, is temperature controlled, its pin isn't live adjustable, its board doesn't exist or the value is out of range.</returns>
    private Result<(IPin Pin, Board Board, double PinValue)> FindTarget(MachineStatePredicted machine)
    {
        if (!machine.Entities.IoDevices.TryGetValue(Output, out IoDevice device))
            return new ArgumentException($"{Output} doesn't exist in machine '{machine.Name}'.");
        if (!device.IsOutput)
            return new InvalidOperationException($"{Output} '{device.Name}' isn't an output.");
        if (device.TemperatureControl is not null)
            return new InvalidOperationException($"{Output} '{device.Name}' is temperature controlled, so only its board sets it.");
        if (!device.Pin.LiveAdjustable)
            return new InvalidOperationException($"The pin of {Output} '{device.Name}' wasn't added as live adjustable, so it can't be set.");
        if (!double.IsFinite(Value) || Value < 0 || Value > 1 || (device.IsDigital && Value is not (0 or 1)))
            return new ArgumentOutOfRangeException(nameof(Value),
                $"{Output} '{device.Name}' needs {(device.IsDigital ? "0 or 1" : "a value from 0 to 1")} but got {Value}.");
        if (!machine.Entities.Boards.TryGetValue(device.Pin.BoardId, out Board? board))
            return new ArgumentException($"Board {device.Pin.BoardId} of {Output} '{device.Name}' doesn't exist in machine '{machine.Name}'.");

        double pinValue = device.Value is DigitalOutput { Inverted: true } ? 1 - Value : Value;
        return (device.Pin, board, pinValue);
    }
}
