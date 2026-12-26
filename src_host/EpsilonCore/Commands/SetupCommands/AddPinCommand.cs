using EpsilonCore.Boards;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a pin to a machine. The pin is named by its board's name for it (<see cref="Boards.Pin.BoardPinName"/>), which
/// must be one of the board's <see cref="BoardIdentity.Pins"/> and able to do what the pin is for.
/// </summary>
/// <param name="Pin">The pin. Its id and its board's pin id are filled in when the command is planned.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
/// <param name="LiveAdjustable">True if the output device on the pin may be set live with
/// <see cref="ImmediateCommands.SetPinOutputImmediateCommand"/> (lights, fans, buzzers). Endstops, Z probes and heaters refuse
/// such pins.</param>
public record AddPinCommand(Pin Pin, CommandSource? Source = null, bool LiveAdjustable = false) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Adds pin '{Pin.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!initialMachine.Entities.Boards.TryGetValue(Pin.BoardId, out Board? board))
            return QueuedCommand.Error(this, $"Board {Pin.BoardId} isn't part of machine '{initialMachine.Name}'");
        if (board.Identity.FindPin(Pin.BoardPinName) is not BoardPin boardPin)
            return QueuedCommand.Error(this, $"Board '{board.Name}' has no pin named '{Pin.BoardPinName}'");

        PinCapabilities needed = (Pin.IsOutput, Pin.IsDigital) switch
        {
            (true, true) => PinCapabilities.DigitalOutput,
            (true, false) => PinCapabilities.Pwm,
            (false, true) => PinCapabilities.DigitalInput,
            (false, false) => PinCapabilities.AnalogInput,
        };
        if (!boardPin.Capabilities.HasFlag(needed))
            return QueuedCommand.Error(this, $"Pin '{boardPin.Name}' of board '{board.Name}' can't be a {needed} pin (it can be: {boardPin.Capabilities})");

        Pin pinToAdd = Pin with
        {
            Id = initialMachine.Entities.Pins.NextId(),
            BoardPinName = boardPin.Name,
            BoardsPinId = boardPin.Id,
            LiveAdjustable = LiveAdjustable,
        };

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                Pins = initialMachine.Entities.Pins.Add(pinToAdd.Id, pinToAdd)
            }
        };

        if (initialMachine.Entities.Pins.ContainsEntityWithName(pinToAdd.Name))
            return QueuedCommand.Warning(this,
                $"A pin with the same name '{pinToAdd.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine);

        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }

    /// <summary>
    /// Finds the machine's copy of a pin that was added with an <see cref="AddPinCommand"/>: the one on the same board
    /// with the same <see cref="IPin.BoardPinName"/>. Its board's pin id is filled in, so entities that use a pin (an
    /// endstop, a heater) keep this copy rather than the one a script built.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="pin">The pin, as a script built it or as the machine knows it.</param>
    /// <returns>The machine's pin, or an error if the pin hasn't been added.</returns>
    internal static Result<Pin> FindAdded(MachineStatePredicted machine, IPin pin)
    {
        Pin? added = machine.Entities.Pins.Values.FirstOrDefault(known => known.BoardId == pin.BoardId &&
            string.Equals(known.BoardPinName, pin.BoardPinName, StringComparison.OrdinalIgnoreCase));
        return added is not null
            ? added
            : new ArgumentException($"Pin '{pin.BoardPinName}' of board {pin.BoardId} hasn't been added to machine '{machine.Name}'; add it with an {nameof(AddPinCommand)} first.");
    }
}
