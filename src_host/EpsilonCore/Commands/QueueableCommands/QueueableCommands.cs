using EpsilonCore.Boards;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Helpers;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.QueueableCommands;

/// <summary>
/// A queueable command whose effect is an <see cref="IImmediateCommand"/>'s, done on the host once everything queued
/// before it has run: when it resolves, the engine's I/O thread sends <see cref="Immediate"/> as if it had been sent with
/// <see cref="Engine.EpsilonEngine.SendImmediateAsync"/>. Its only queued message is a <see cref="CommandCode.MARKER"/> to
/// each board, which completes when the board gets there. It is checked against the
/// predicted machine when it is planned, so a command that can't work is an invalid command then, not a surprise later.
/// The boards' completion reports arrive within milliseconds of a command finishing, so the immediate command acts
/// that close to its place in the program.
/// </summary>
public interface IQueuedImmediateCommand : ICommand
{
    /// <summary>
    /// The immediate command sent once everything before this one has run.
    /// </summary>
    public IImmediateCommand Immediate { get; }
}

/// <summary>
/// Helpers for <see cref="IQueuedImmediateCommand"/>s.
/// </summary>
internal static class QueuedImmediate
{
    /// <summary>
    /// Checks that the command's immediate command can be built for the machine, and plans it with a
    /// <see cref="CommandCode.MARKER"/> to every board and no change to the machine: the command resolves once every
    /// board has reached it, so everything before it has run, and the I/O thread then sends the immediate command.
    /// </summary>
    /// <param name="command">The queueable command.</param>
    /// <param name="initialMachine">The machine it is planned on.</param>
    /// <returns>The planned command, or an error if the immediate command can't be built.</returns>
    public static QueuedCommand Plan(IQueuedImmediateCommand command, MachineStatePredicted initialMachine)
    {
        ImmediateCommandContext context = new(initialMachine,
            [.. initialMachine.ActiveBoards.Select(board => board.CommunicatorId).Order()]);
        Result<IImmutableList<BoardMessage>> messages = command.Immediate.CreateMessages(context);
        if (messages.IsError)
            return QueuedCommand.Error(command, messages.Exception.Message);
        return QueuedCommand.Success(command, initialMachine, initialMachine).WithMessages(
            [.. initialMachine.ActiveBoards.Select(board => board.CommunicatorId).Distinct().Order()
                .Select(communicator => BoardMessage.Encode(communicator, nameof(CommandCode.MARKER)))]);
    }
}

/// <summary>
/// Stops every board when the queue gets there (G-code's <c>M112</c>), as <see cref="EmergencyStopImmediateCommand"/>
/// does at once: each board gets a <see cref="CommandCode.QUEUED_EMERGENCY_STOP"/> scheduled at the same time as the
/// rest of the queue, discards its buffer, turns heaters and motors off and reports it is emergency stopped, and the
/// host then stops the machine as after an immediate emergency stop.
/// </summary>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record EmergencyStopQueueableCommand(CommandSource? Source = null) : IScheduledCommand
{
    /// <inheritdoc />
    public string Description => "Emergency stop";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (initialMachine.Entities.Boards.Count <= 0)
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' has no boards to stop");
        return QueuedCommand.Success(this, initialMachine, initialMachine).WithMessages(
            [.. initialMachine.ActiveBoards.Select(board =>
                BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.QUEUED_EMERGENCY_STOP)))]);
    }
}

/// <summary>
/// Pauses the machine once everything before it has run (G-code's <c>M25</c>, <c>M226</c>, <c>M600</c> and
/// <c>M601</c>), as <see cref="PauseImmediateCommand"/> does at once. It needs the machine at rest and is a barrier
/// (<see cref="Planning.MotionPlanner.IsBarrier"/>): nothing after it is planned or sent before it resolves, so the
/// machine pauses exactly there and <see cref="ResumeImmediateCommand"/> carries on with the next command.
/// </summary>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record PauseQueueableCommand(CommandSource? Source = null) : IQueuedImmediateCommand
{
    /// <inheritdoc />
    public IImmediateCommand Immediate { get; } = new PauseImmediateCommand();

    /// <inheritdoc />
    public string Description => "Pause";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedImmediate.Plan(this, initialMachine);
}

/// <summary>
/// Asks every board for a status report once everything before it has run (G-code's <c>M105</c>, <c>M114</c> and
/// <c>M119</c>), as <see cref="StatusQueryImmediateCommand"/> does at once.
/// </summary>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record StatusQueryQueueableCommand(CommandSource? Source = null) : IQueuedImmediateCommand
{
    /// <inheritdoc />
    public IImmediateCommand Immediate { get; } = new StatusQueryImmediateCommand();

    /// <inheritdoc />
    public string Description => "Query board status";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedImmediate.Plan(this, initialMachine);
}

/// <summary>
/// Starts or stops watching a digital input once everything before it has run, as
/// <see cref="WatchPinImmediateCommand"/> does at once.
/// </summary>
/// <param name="Input">Key of the digital input to watch.</param>
/// <param name="Debounce">How long the level must be steady before a change is reported, or null for the input's.</param>
/// <param name="Edges">Which changes to report (see <see cref="WatchPinImmediateCommand"/>).</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record WatchPinQueueableCommand(
    IoDeviceKey Input,
    Duration? Debounce = null,
    PinEdges Edges = PinEdges.Both,
    CommandSource? Source = null) : IQueuedImmediateCommand
{
    /// <inheritdoc />
    public IImmediateCommand Immediate => new WatchPinImmediateCommand(Input, Debounce, Edges);

    /// <inheritdoc />
    public string Description => Immediate.Description;

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedImmediate.Plan(this, initialMachine);
}

/// <summary>
/// Babysteps an actuator once everything before it has run (G-code's <c>M290</c>), as
/// <see cref="BabystepImmediateCommand"/> does at once; the offset is recorded in the machine's live adjustments.
/// </summary>
/// <param name="Babystep">The babystep to send.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record BabystepQueueableCommand(BabystepImmediateCommand Babystep, CommandSource? Source = null) : IQueuedImmediateCommand
{
    /// <inheritdoc />
    public IImmediateCommand Immediate => Babystep;

    /// <inheritdoc />
    public string Description => Babystep.Description;

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedImmediate.Plan(this, initialMachine);
}

/// <summary>
/// Sets a heater's temperature offset once everything before it has run, as
/// <see cref="SetTemperatureOffsetImmediateCommand"/> does at once.
/// </summary>
/// <param name="HeaterId">Id of the heater.</param>
/// <param name="Offset">The offset.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetTemperatureOffsetQueueableCommand(uint HeaterId, TemperatureDelta Offset, CommandSource? Source = null)
    : IQueuedImmediateCommand
{
    /// <inheritdoc />
    public IImmediateCommand Immediate => new SetTemperatureOffsetImmediateCommand(HeaterId, Offset);

    /// <inheritdoc />
    public string Description => Immediate.Description;

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine) =>
        QueuedImmediate.Plan(this, initialMachine);
}

/// <summary>
/// Sets the program's speed factor (G-code's <c>M220</c>): the moves planned after it are solved at it times the
/// machine's live speed factor. Unlike <see cref="SetSpeedFactorImmediateCommand"/>, which changes the live factor at
/// once, it is predicted in <see cref="ProgramModes.SpeedFactor"/>, so it only changes the moves after it. Sends nothing.
/// </summary>
/// <param name="Factor">The factor, from <see cref="Constants.MIN_SPEED_FACTOR"/> to
/// <see cref="Constants.MAX_SPEED_FACTOR"/>.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetSpeedFactorQueueableCommand(double Factor, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Set the program's speed factor to {Factor:P0}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!double.IsFinite(Factor) || Factor < Constants.MIN_SPEED_FACTOR || Factor > Constants.MAX_SPEED_FACTOR)
            return QueuedCommand.Error(this,
                $"The speed factor must be from {Constants.MIN_SPEED_FACTOR:P0} to {Constants.MAX_SPEED_FACTOR:P0} but was {Factor:P0}");
        return QueuedCommand.Success(this, initialMachine, initialMachine with
        {
            ProgramModes = initialMachine.ProgramModes with { SpeedFactor = Factor },
        });
    }
}

/// <summary>
/// Sets an output <see cref="IoDevice"/> (such as a fan) when the queue gets there (G-code's <c>M106</c> and
/// <c>M107</c>), with a queued <see cref="CommandCode.QUEUED_SET_PIN_OUTPUT"/>, so it changes between the moves around
/// it. Unlike <see cref="SetPinOutputImmediateCommand"/>, its pin needn't be live adjustable. A temperature controlled
/// output (<see cref="IoDevice.TemperatureControl"/>) is refused: its board sets it.
/// </summary>
/// <param name="Output">Key of the output device.</param>
/// <param name="Value">How far on the device is, from 0 to 1: 0 or 1 for a digital output. An inverted
/// <see cref="DigitalOutput"/>'s pin is driven low for 1.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record SetPinOutputQueueableCommand(IoDeviceKey Output, double Value, CommandSource? Source = null) : IScheduledCommand
{
    /// <inheritdoc />
    public string Description => $"Set {Output} to {Value}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!initialMachine.Entities.IoDevices.TryGetValue(Output, out IoDevice device))
            return QueuedCommand.Error(this, $"{Output} doesn't exist in machine '{initialMachine.Name}'");
        if (!device.IsOutput)
            return QueuedCommand.Error(this, $"{Output} '{device.Name}' isn't an output");
        if (device.TemperatureControl is not null)
            return QueuedCommand.Error(this, $"{Output} '{device.Name}' is temperature controlled, so only its board sets it");
        if (!double.IsFinite(Value) || Value < 0 || Value > 1 || (device.IsDigital && Value is not (0 or 1)))
            return QueuedCommand.Error(this, $"{Output} '{device.Name}' needs {(device.IsDigital ? "0 or 1" : "a value from 0 to 1")} but got {Value}");
        if (!initialMachine.Entities.Boards.TryGetValue(device.Pin.BoardId, out Board? board))
            return QueuedCommand.Error(this, $"Board {device.Pin.BoardId} of {Output} '{device.Name}' doesn't exist in machine '{initialMachine.Name}'");

        double pinValue = device.Value is DigitalOutput { Inverted: true } ? 1 - Value : Value;
        return QueuedCommand.Success(this, initialMachine, initialMachine).WithMessages(
            [BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.QUEUED_SET_PIN_OUTPUT), device.Pin.BoardsPinId, pinValue)]);
    }
}
