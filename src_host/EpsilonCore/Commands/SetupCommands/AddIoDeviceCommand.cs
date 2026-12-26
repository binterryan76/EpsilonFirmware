using EpsilonCore.Boards;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using GenericHelpers;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds an <see cref="IoDevice"/> (a fan, an LED, a button and so on) to a machine, keyed by its
/// <see cref="IoDevice.Key"/>. Its pin must have been added with an <see cref="AddPinCommand"/>, be of the same kind
/// (digital or analog, input or output) and not be used by anything else. Sends nothing to the board.
/// </summary>
/// <param name="Device">The device. Its pin is replaced by the machine's copy when the command is planned.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddIoDeviceCommand(IoDevice Device, CommandSource? Source = null) : ICommand
{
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

        IoDevice deviceToAdd = Device.WithPin(pin.Value);
        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                IoDevices = initialMachine.Entities.IoDevices.Add(device.Key, deviceToAdd),
            }
        };

        if (initialMachine.Entities.IoDevices.Values.Any(other => other.Name == device.Name))
            return QueuedCommand.Warning(this,
                $"An I/O device with the same name '{device.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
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
