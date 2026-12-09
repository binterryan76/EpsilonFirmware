using EpsilonCore.Communication;
using EpsilonCore.Helpers;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Boards;

/// <summary>
/// What a board's pin can do, as reported in <c>PIN_LIST</c>. The values match the firmware's
/// <c>epsilon::hal::PinCapability</c>.
/// </summary>
[Flags]
public enum PinCapabilities : byte
{
    /// <summary>
    /// Nothing.
    /// </summary>
    None = 0,

    /// <summary>
    /// Can be read as high or low (endstops, switches).
    /// </summary>
    DigitalInput = 0x01,

    /// <summary>
    /// Can be driven high or low (step, direction, enable, fans).
    /// </summary>
    DigitalOutput = 0x02,

    /// <summary>
    /// Can output a duty cycle (heaters, fans, lights).
    /// </summary>
    Pwm = 0x04,

    /// <summary>
    /// Can be read by the ADC (thermistors).
    /// </summary>
    AnalogInput = 0x08,
}

/// <summary>
/// One of a board's pins, as the board reported it.
/// </summary>
/// <param name="Id">The board's pin id, sent in messages that name a pin: its index in the pin list.</param>
/// <param name="Name">The pin's name on the MCU (such as <c>GPIO5</c> or <c>PA3</c>), used in scripts.</param>
/// <param name="Capabilities">What the pin can do.</param>
public sealed record BoardPin(byte Id, string Name, PinCapabilities Capabilities);

/// <summary>
/// What a board is, as it reported in <c>IDENTIFY_RESPONSE</c> and <c>PIN_LIST</c> (the firmware is the single source
/// of truth for hardware facts). Get one with <see cref="Engine.EpsilonEngine.IdentifyBoardAsync"/> and pass it to the
/// <see cref="Board"/> added with <see cref="Commands.SetupCommands.AddBoardCommand"/>.
/// </summary>
/// <param name="BoardName">The board's name, such as <c>BTT SKR Pico</c>.</param>
/// <param name="FirmwareVersion">The firmware's version.</param>
/// <param name="SchemaHash">The hash of the firmware's <c>protocol.def</c>.</param>
/// <param name="RestartId">The id the board chose when it started; it changes when the board reboots.</param>
/// <param name="ClockFrequency">The rate of the board's clock.</param>
/// <param name="CommandBufferBytes">The size of the board's command buffer, in bytes of queued commands.</param>
/// <param name="UniqueId">The MCU's unique id, which tells boards apart.</param>
/// <param name="Pins">Every pin, in pin id order.</param>
public sealed record BoardIdentity(
    string BoardName,
    uint FirmwareVersion,
    uint SchemaHash,
    uint RestartId,
    Frequency ClockFrequency,
    uint CommandBufferBytes,
    ImmutableArray<byte> UniqueId,
    IImmutableList<BoardPin> Pins)
{
    /// <summary>
    /// Finds a pin by its name on the MCU, ignoring case.
    /// </summary>
    /// <param name="name">The name, such as <c>GPIO5</c>.</param>
    /// <returns>The pin, or null if the board has no pin with that name.</returns>
    public BoardPin? FindPin(string name) =>
        Pins.FirstOrDefault(pin => string.Equals(pin.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Checks that the board speaks this host's protocol: the same <c>protocol.def</c> and the firmware version the host
    /// was built for (the version also covers changes outside <c>protocol.def</c>, such as framing and packing).
    /// </summary>
    /// <returns>Success, or an error describing the mismatch.</returns>
    public Result CheckCompatible()
    {
        Result<SchemaDefinition> schema = CommunicationSchema.Definition;
        if (schema.IsError)
            return schema.Exception;
        if (SchemaHash != schema.Value.Hash)
            return new InvalidDataException(
                $"'{BoardName}' uses a different protocol.def (schema hash 0x{SchemaHash:X8}, the host's is 0x{schema.Value.Hash:X8}). Reflash it.");
        if (FirmwareVersion != Constants.FIRMWARE_VERSION)
            return new InvalidDataException(
                $"'{BoardName}' runs firmware version {FirmwareVersion}, but the host needs version {Constants.FIRMWARE_VERSION}. Reflash it.");
        return Result.Success;
    }
}
