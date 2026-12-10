using EpsilonCore.Boards;
using EpsilonCore.Communication;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Commands.ImmediateCommands;

/// <summary>
/// Which changes of a watched pin a board reports. Mirrors the <c>PIN_EDGES</c> enum of <c>protocol.def</c>.
/// </summary>
public enum PinEdges : byte
{
    /// <summary>
    /// None: stops watching the pin.
    /// </summary>
    None = 0,
    /// <summary>
    /// Changes from low to high.
    /// </summary>
    Rising = 1,
    /// <summary>
    /// Changes from high to low.
    /// </summary>
    Falling = 2,
    /// <summary>
    /// Every change.
    /// </summary>
    Both = 3,
}

/// <summary>
/// Starts (or, with <see cref="PinEdges.None"/>, stops) watching a digital input, such as an endstop, a filament sensor
/// or a button. The board reports the pin's level once when watching starts, then each change in
/// <see cref="Edges"/> once the level has been steady for <see cref="Debounce"/>. Each report raises a
/// <see cref="Machines.Events.DigitalInputChangedEvent"/> for triggers and updates
/// <see cref="Machines.MachineStateMeasured.DigitalInputs"/>.
///
/// Watching is board configuration: a board that restarts, or a machine that is rebuilt, forgets it, so add watches in
/// the machine's initialization routine.
/// </summary>
/// <param name="PinId">Id of the machine's pin to watch; it must be a digital input.</param>
/// <param name="Debounce">How long the level must be steady before a change is reported (at most 10 s).</param>
/// <param name="Edges">Which changes to report.</param>
public record WatchPinCommand(uint PinId, Duration Debounce, PinEdges Edges = PinEdges.Both) : IImmediateCommand
{
    /// <summary>
    /// The longest debounce time accepted.
    /// </summary>
    private static readonly Duration MaxDebounce = Duration.FromSeconds(10);

    /// <inheritdoc />
    public string Description => Edges == PinEdges.None
        ? $"Stop watching pin {PinId}"
        : $"Watch pin {PinId} ({Edges} edges, debounce {Debounce})";

    /// <inheritdoc />
    public ImmediateHostAction HostAction => ImmediateHostAction.None;

    /// <inheritdoc />
    public Result<IImmutableList<BoardMessage>> CreateMessages(ImmediateCommandContext context)
    {
        if (Debounce < Duration.Zero || Debounce > MaxDebounce)
            return new ArgumentOutOfRangeException(nameof(Debounce), $"The debounce time must be from 0 to {MaxDebounce}.");

        if (!context.CurrentMachine.Entities.Pins.TryGetValue(PinId, out Pin? pin))
            return new ArgumentException($"Pin {PinId} isn't assigned to machine '{context.CurrentMachine.Name}'.");

        if (pin.IsOutput || !pin.IsDigital)
            return new ArgumentException($"Pin {PinId} ('{pin.Name}') isn't a digital input.");

        if (!context.CurrentMachine.Entities.Boards.TryGetValue(pin.BoardId, out Board? board))
            return new ArgumentException($"Board {pin.BoardId} of pin {PinId} isn't assigned to machine '{context.CurrentMachine.Name}'.");

        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.WATCH_PIN),
            pin.BoardsPinId, Debounce, SchemaValue.FromEnum(Edges));
        if (message.IsError)
            return message.Exception!;

        return ImmutableList.Create(message.Value!);
    }
}
