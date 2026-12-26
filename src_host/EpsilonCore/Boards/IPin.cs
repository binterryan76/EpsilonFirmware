using EpsilonCore.Communication;
using EpsilonCore.Machines;

namespace EpsilonCore.Boards;

/// <summary>
/// A pin of one of the machine's boards.
/// </summary>
public interface IPin : IEntity
{
    /// <summary>
    /// The board's name for the pin (such as <c>GPIO5</c> or <c>PA3</c>), one of its <see cref="BoardIdentity.Pins"/>.
    /// </summary>
    public string BoardPinName { get; init; }

    /// <summary>
    /// The board's id for the pin, sent over the <see cref="ICommunicator"/> to name it. Looked up from
    /// <see cref="BoardPinName"/> when the pin is added.
    /// </summary>
    public byte BoardsPinId { get; init; }

    /// <summary>
    /// ID of the board the pin belongs to.
    /// </summary>
    public uint BoardId { get; init; }

    /// <summary>
    /// True if the machine drives the pin, false if it reads it.
    /// </summary>
    public bool IsOutput { get; init; }

    /// <summary>
    /// True for a digital (high or low) pin, false for an analog one.
    /// </summary>
    public bool IsDigital { get; init; }

    /// <summary>
    /// True if the output device on the pin may be set live with <see cref="Commands.ImmediateCommands.SetPinOutputImmediateCommand"/>
    /// (lights, buzzers). Commands whose planning depends on the pin's state refuse such a pin.
    /// </summary>
    public bool LiveAdjustable { get; }

}
