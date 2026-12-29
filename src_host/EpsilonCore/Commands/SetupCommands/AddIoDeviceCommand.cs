using EpsilonCore.Boards;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Thermal;
using EpsilonProtocol;
using GenericHelpers;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds an <see cref="IoDevice"/> (a fan, an LED, a button and so on) to a machine, keyed by its
/// <see cref="IoDevice.Key"/>. Its pin must have been added with an <see cref="AddPinCommand"/>, be of the same kind
/// (digital or analog, input or output) and not be used by anything else. Sends nothing to the board, except for an
/// output with a <see cref="IoDevice.TemperatureControl"/>, which it sets up on its board with
/// <c>CONFIG_TEMPERATURE_FAN</c>: its thermometer must have been added on the same board, its pin can't be live
/// adjustable, and a board runs at most <see cref="MAX_TEMPERATURE_CONTROLLED_PER_BOARD"/> of them.
/// </summary>
/// <param name="Device">The device. Its pin is replaced by the machine's copy when the command is planned.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddIoDeviceCommand(IoDevice Device, CommandSource? Source = null) : ICommand
{
    /// <summary>
    /// The most temperature controlled outputs one board runs (<c>thermal::MAX_TEMPERATURE_FANS</c> in the firmware).
    /// </summary>
    public const int MAX_TEMPERATURE_CONTROLLED_PER_BOARD = 8;

    /// <inheritdoc />
    public string Description { get; } = Device.Value is IIoDevice device
        ? $"Add {device.Key} '{device.Name}' to a machine"
        : "Add an I/O device to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Device.Value is not IIoDevice device)
            return QueuedCommand.Error(this, $"The {nameof(IoDevice)} holds no device");
        if (initialMachine.Entities.IoDevices.TryGetValue(device.Key, out IoDevice existing))
            return QueuedCommand.Error(this,
                $"{device.Key} is already '{existing.Name}' in machine '{initialMachine.Name}'");
        if (Device.Value is DigitalInput input &&
            (input.Debounce < UnitsNet.Duration.Zero || input.Debounce > DigitalInput.MaxDebounce))
            return QueuedCommand.Error(this,
                $"The debounce time of {device.Key} '{device.Name}' must be from 0 to {DigitalInput.MaxDebounce}");

        Result<Pin> pin = AddPinCommand.FindAdded(initialMachine, device.Pin);
        if (pin.IsError)
            return QueuedCommand.Error(this, pin.Exception.Message);
        if (pin.Value.IsOutput != Device.IsOutput || pin.Value.IsDigital != Device.IsDigital)
            return QueuedCommand.Error(this,
                $"Pin '{pin.Value.Name}' is {Kind(pin.Value.IsDigital, pin.Value.IsOutput)}, so it can't be {device.Key} '{device.Name}', which is {Kind(Device.IsDigital, Device.IsOutput)}");
        if (FindUser(initialMachine, pin.Value) is string user)
            return QueuedCommand.Error(this,
                $"Pin '{pin.Value.Name}' is already used by {user}, so it can't be {device.Key} '{device.Name}'");

        if (Device.TemperatureControl is TemperatureControl control &&
            CheckTemperatureControl(initialMachine, device, pin.Value, control) is string controlError)
            return QueuedCommand.Error(this, controlError);

        IoDevice deviceToAdd = Device.WithPin(pin.Value);
        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                IoDevices = initialMachine.Entities.IoDevices.Add(device.Key, deviceToAdd),
            }
        };

        Result<BoardMessage[]> messages = CreateMessages(resultantMachine.Entities, device.Key);
        if (messages.IsError)
            return QueuedCommand.Error(this, messages.Exception!.Message);

        QueuedCommand result = initialMachine.Entities.IoDevices.Values.Any(other => other.Name == device.Name)
            ? QueuedCommand.Warning(this,
                $"An I/O device with the same name '{device.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine)
            : QueuedCommand.Success(this, initialMachine, resultantMachine);
        return messages.Value!.Length == 0
            ? result
            : result.WithMessages(messages.Value!.Select(message => (Result<BoardMessage>)message));
    }

    /// <summary>
    /// Builds the board setup of a stored I/O device: <c>CONFIG_TEMPERATURE_FAN</c> with its pin, its thermometer's pin,
    /// whether it is inverted and its temperatures for an output with a <see cref="IoDevice.TemperatureControl"/>, and
    /// nothing for any other device (the board sets GPIOs up on first use). Used when it is added and to set it up again.
    /// </summary>
    /// <param name="entities">The entities it is stored in, with its board and thermometer.</param>
    /// <param name="key">Its key.</param>
    /// <returns>The messages (none or one), or why they can't be built, such as a <see cref="KeyNotFoundException"/>
    /// if it isn't stored.</returns>
    public static Result<BoardMessage[]> CreateMessages(Entities entities, IoDeviceKey key)
    {
        if (!entities.IoDevices.TryGetValue(key, out IoDevice device))
            return new KeyNotFoundException($"{key} hasn't been added");
        if (device.TemperatureControl is not TemperatureControl control)
            return Array.Empty<BoardMessage>();
        if (!entities.Boards.TryGetValue(device.Pin.BoardId, out Board? board))
            return new ArgumentException($"Board {device.Pin.BoardId} of {key} '{device.Name}' doesn't exist");
        if (!entities.Thermometers.TryGetValue(control.ThermometerId, out Thermometer? thermometer))
            return new ArgumentException($"Thermometer {control.ThermometerId} of {key} '{device.Name}' doesn't exist");

        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.CONFIG_TEMPERATURE_FAN),
            device.Pin.BoardsPinId, thermometer.Pin.BoardsPinId, device.IsInverted, control.OnAbove, control.Hysteresis);
        return message.IsError ? message.Exception! : new[] { message.Value! };
    }

    /// <summary>
    /// Checks an output's <see cref="TemperatureControl"/> against the machine it is added to.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="device">The device.</param>
    /// <param name="pin">The machine's copy of its pin.</param>
    /// <param name="control">Its temperature control.</param>
    /// <returns>Why it can't be added, or null if it can.</returns>
    private static string? CheckTemperatureControl(MachineStatePredicted machine, IIoDevice device, Pin pin, TemperatureControl control)
    {
        string name = $"{device.Key} '{device.Name}'";
        if (!machine.Entities.Thermometers.TryGetValue(control.ThermometerId, out Thermometer? thermometer))
            return $"Thermometer {control.ThermometerId} of {name} hasn't been added; add it with an {nameof(AddThermometerCommand)} first";
        if (thermometer.Pin.BoardId != pin.BoardId)
            return $"Thermometer '{thermometer.Name}' of {name} must be on the same board as the device, since the board controls it by itself";
        if (pin.LiveAdjustable)
            return $"Pin '{pin.Name}' of {name} is live adjustable, but a temperature controlled output is set only by its board";
        double onAbove = control.OnAbove.Kelvins, hysteresis = control.Hysteresis.Kelvins;
        if (!double.IsFinite(onAbove) || onAbove <= 0)
            return $"The temperature at which {name} switches on must be above absolute zero";
        if (!double.IsFinite(hysteresis) || hysteresis < 0 || hysteresis >= onAbove)
            return $"The hysteresis of {name} must be from 0 to less than the temperature at which it switches on";
        int onBoard = machine.Entities.IoDevices.Values.Count(other =>
            other.TemperatureControl is not null && other.Pin.BoardId == pin.BoardId);
        if (onBoard >= MAX_TEMPERATURE_CONTROLLED_PER_BOARD)
            return $"Board {pin.BoardId} already runs {MAX_TEMPERATURE_CONTROLLED_PER_BOARD} temperature controlled outputs, the most a board can";
        return null;
    }

    /// <summary>
    /// Describes a kind of pin or device for messages.
    /// </summary>
    /// <param name="isDigital">True for digital, false for analog.</param>
    /// <param name="isOutput">True for an output, false for an input.</param>
    /// <returns>Such as "a digital input".</returns>
    private static string Kind(bool isDigital, bool isOutput) =>
        $"{(isDigital ? "a digital" : "an analog")} {(isOutput ? "output" : "input")}";

    /// <summary>
    /// Finds what already uses a pin: another I/O device, a heater or a thermometer.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="pin">The machine's copy of the pin.</param>
    /// <returns>A description of what uses it, or null if nothing does.</returns>
    private static string? FindUser(MachineStatePredicted machine, Pin pin)
    {
        Entities entities = machine.Entities;
        bool IsPin(IPin other) => other.BoardId == pin.BoardId &&
            string.Equals(other.BoardPinName, pin.BoardPinName, StringComparison.OrdinalIgnoreCase);

        foreach (IoDevice other in entities.IoDevices.Values)
            if (IsPin(other.Pin))
                return $"{other.Key} '{other.Name}'";
        foreach (Thermal.Heater heater in entities.Heaters.Values)
            if (IsPin(heater.Pin))
                return $"heater '{heater.Name}'";
        foreach (Thermal.Thermometer thermometer in entities.Thermometers.Values)
            if (IsPin(thermometer.Pin))
                return $"thermometer '{thermometer.Name}'";
        return null;
    }
}
