using EpsilonCore.Boards;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonProtocol;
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
/// Starts (or, with <see cref="PinEdges.None"/>, stops) watching a <see cref="DigitalInput"/>, such as an endstop, a
/// filament sensor or a button. The board reports the input once when watching starts, then each change in
/// <see cref="Edges"/> once its level has been steady for the debounce time. Each report raises a
/// <see cref="Machines.Events.DigitalInputChangedEvent"/> for triggers and updates
/// <see cref="Machines.MachineStateMeasured.DigitalInputs"/>.
///
/// Watching is board configuration: a board that restarts, or a machine that is rebuilt, forgets it, so add watches in
/// the machine's initialization routine.
/// </summary>
/// <param name="Input">Key of the digital input to watch.</param>
/// <param name="Debounce">How long the level must be steady before a change is reported (at most 10 s), or null for
/// the input's <see cref="DigitalInput.Debounce"/>.</param>
/// <param name="Edges">Which changes to report: <see cref="PinEdges.Rising"/> when the input becomes active,
/// <see cref="PinEdges.Falling"/> when it stops being active (for an <see cref="DigitalInput.Inverted"/> input, the
/// pin's falling and rising edges).</param>
public record WatchPinImmediateCommand(IoDeviceKey Input, Duration? Debounce = null, PinEdges Edges = PinEdges.Both) : IImmediateCommand
{
    /// <summary>
    /// The longest debounce time accepted.
    /// </summary>
    private static readonly Duration MaxDebounce = Duration.FromSeconds(10);

    /// <inheritdoc />
    public string Description => Edges == PinEdges.None
        ? $"Stop watching {Input}"
        : $"Watch {Input} ({Edges} edges{(Debounce is Duration debounce ? $", debounce {debounce}" : "")})";

    /// <inheritdoc />
    public ImmediateHostAction HostAction => ImmediateHostAction.None;

    /// <inheritdoc />
    public Result<IImmutableList<BoardMessage>> CreateMessages(ImmediateCommandContext context)
    {
        MachineStatePredicted machine = context.CurrentMachine;
        if (!machine.Entities.IoDevices.TryGetValue(Input, out IoDevice device))
            return new ArgumentException($"{Input} isn't part of machine '{machine.Name}'.");
        if (device.Value is not DigitalInput input)
            return new ArgumentException($"{Input} ('{device.Name}') isn't a digital input.");

        Duration debounce = Debounce ?? input.Debounce;
        if (debounce < Duration.Zero || debounce > MaxDebounce)
            return new ArgumentOutOfRangeException(nameof(Debounce), $"The debounce time must be from 0 to {MaxDebounce}.");

        if (!machine.Entities.Boards.TryGetValue(input.Pin.BoardId, out Board? board))
            return new ArgumentException($"Board {input.Pin.BoardId} of {Input} isn't part of machine '{machine.Name}'.");

        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.WATCH_PIN),
            input.Pin.BoardsPinId, debounce, SchemaValue.FromEnum(PinEdgesOf(input)));
        if (message.IsError)
            return message.Exception!;

        return ImmutableList.Create(message.Value!);
    }

    /// <summary>
    /// Turns <see cref="Edges"/> into the pin's edges: swapped for an inverted input.
    /// </summary>
    /// <param name="input">The input.</param>
    /// <returns>The pin's edges to report.</returns>
    private PinEdges PinEdgesOf(DigitalInput input) => (input.Inverted, Edges) switch
    {
        (true, PinEdges.Rising) => PinEdges.Falling,
        (true, PinEdges.Falling) => PinEdges.Rising,
        _ => Edges,
    };
}
