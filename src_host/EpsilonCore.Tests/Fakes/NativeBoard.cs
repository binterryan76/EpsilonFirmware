using System.Runtime.InteropServices;

namespace EpsilonCore.Tests.Fakes;

/// <summary>
/// One message value crossing the C boundary (<c>epsilon_raw_value</c>): TEXT and BYTES are an offset into a separate
/// byte array.
/// </summary>
/// <param name="Bits">Integer, float or bool bits, or a REPEAT's entry count.</param>
/// <param name="Offset">TEXT and BYTES: offset of the bytes in the accompanying byte array.</param>
/// <param name="Length">TEXT and BYTES: number of bytes.</param>
[StructLayout(LayoutKind.Sequential)]
internal record struct NativeRawValue(ulong Bits, uint Offset, uint Length);

/// <summary>
/// The real MCU firmware core (<c>src_mcu</c>), built by CMake as the desktop DLL <c>epsilon_mcu_desktop</c> and
/// copied next to the tests by the <c>BuildMcuDesktop</c> target in <c>EpsilonCore.Tests.csproj</c>.
/// Declarations match <c>src_mcu/ports/desktop/epsilon_desktop.h</c>. The DLL simulates one board per process, and
/// its board functions are not thread safe; the schema and framing functions are.
/// <see cref="FakeBoard"/> switches to it in stage 2 of "Communication protocol v2".
/// </summary>
internal static class NativeBoard
{
    /// <summary>
    /// The library name. .NET adds the platform's prefix and extension (<c>.dll</c>, <c>lib….so</c>).
    /// </summary>
    private const string LIBRARY = "epsilon_mcu_desktop";

    /// <summary>
    /// The C API version these declarations were written for (<c>EPSILON_DESKTOP_ABI_VERSION</c>).
    /// </summary>
    public const int EXPECTED_ABI_VERSION = 2;

    /// <summary>
    /// Gets the schema hash the firmware core was built with.
    /// </summary>
    /// <returns>The hash CMake calculated from <c>protocol.def</c>.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_schema_hash")]
    public static extern uint SchemaHash();

    /// <summary>
    /// Encodes a message (or a command's result data) with the firmware's encoder.
    /// </summary>
    /// <param name="code">The message code, or the command's code for result data.</param>
    /// <param name="isResult">1 to encode result data.</param>
    /// <param name="values">The values in schema order.</param>
    /// <param name="count">The number of values.</param>
    /// <param name="blob">The bytes that TEXT and BYTES values point into.</param>
    /// <param name="output">Where to write the bytes.</param>
    /// <param name="capacity">The size of <paramref name="output"/>.</param>
    /// <returns>The bytes written, or minus the firmware's error code.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_encode_message")]
    public static extern int EncodeMessage(byte code, byte isResult, NativeRawValue[] values, nuint count, byte[] blob,
        [Out] byte[] output, nuint capacity);

    /// <summary>
    /// Decodes a message (or a command's result data) with the firmware's decoder.
    /// </summary>
    /// <param name="bytes">The bytes; TEXT and BYTES values come back as offsets into them.</param>
    /// <param name="length">The number of bytes.</param>
    /// <param name="isResult">1 to decode result data.</param>
    /// <param name="resultOf">For result data, the command's code.</param>
    /// <param name="code">Receives the message code.</param>
    /// <param name="values">Receives the values.</param>
    /// <param name="capacity">The size of <paramref name="values"/>.</param>
    /// <param name="count">Receives the number of values.</param>
    /// <returns>The bytes read, or minus the firmware's error code.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_decode_message")]
    public static extern int DecodeMessage(byte[] bytes, nuint length, byte isResult, byte resultOf, out byte code,
        [Out] NativeRawValue[] values, nuint capacity, out nuint count);

    /// <summary>
    /// Calculates a CRC-16/CCITT-FALSE with the firmware's framing code.
    /// </summary>
    /// <param name="bytes">The bytes.</param>
    /// <param name="length">The number of bytes.</param>
    /// <returns>The CRC.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_crc16")]
    public static extern ushort Crc16(byte[] bytes, nuint length);

    /// <summary>
    /// Encodes a frame with the firmware's framing code.
    /// </summary>
    /// <param name="content">The frame's content.</param>
    /// <param name="length">The number of content bytes.</param>
    /// <param name="output">Where to write the frame.</param>
    /// <param name="capacity">The size of <paramref name="output"/>.</param>
    /// <returns>The bytes written, delimiter included, or minus the firmware's error code.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_frame_encode")]
    public static extern int FrameEncode(byte[] content, nuint length, [Out] byte[] output, nuint capacity);

    /// <summary>
    /// Decodes a frame (without its delimiter) with the firmware's framing code.
    /// </summary>
    /// <param name="encoded">The frame's bytes.</param>
    /// <param name="length">The number of bytes.</param>
    /// <param name="output">Where to write the content.</param>
    /// <param name="capacity">The size of <paramref name="output"/>.</param>
    /// <returns>The content length, or minus the firmware's error code.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_frame_decode")]
    public static extern int FrameDecode(byte[] encoded, nuint length, [Out] byte[] output, nuint capacity);

    /// <summary>
    /// Gets the version of the DLL's C API.
    /// </summary>
    /// <returns>The DLL's <c>EPSILON_DESKTOP_ABI_VERSION</c>.</returns>
    /// <exception cref="DllNotFoundException">The DLL wasn't built or copied next to the tests.</exception>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_abi_version")]
    public static extern int AbiVersion();

    /// <summary>
    /// Gets the version of the firmware core.
    /// </summary>
    /// <returns>The core's <c>epsilon::FIRMWARE_VERSION</c>.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_firmware_version")]
    public static extern uint FirmwareVersion();

    /// <summary>
    /// Simulates a board power-up: clears the clock and both byte queues, then sets up the core.
    /// </summary>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_start")]
    public static extern void Start();

    /// <summary>
    /// Moves the simulated board clock forward, then runs one poll of the core.
    /// </summary>
    /// <param name="ticks">How many ticks to advance the clock by.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_advance")]
    public static extern void Advance(ulong ticks);

    /// <summary>
    /// Gets the simulated board clock.
    /// </summary>
    /// <returns>The board clock, in ticks.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_ticks")]
    public static extern ulong Ticks();

    /// <summary>
    /// Passes bytes from the host to the board.
    /// </summary>
    /// <param name="data">The bytes.</param>
    /// <param name="length">How many bytes of <paramref name="data"/> to pass.</param>
    /// <returns>The number of bytes the board accepted.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_send_to_board")]
    public static extern nuint SendToBoard(byte[] data, nuint length);

    /// <summary>
    /// Takes bytes the board sent to the host.
    /// </summary>
    /// <param name="buffer">Where to put the bytes.</param>
    /// <param name="capacity">The size of <paramref name="buffer"/>.</param>
    /// <returns>The number of bytes written to <paramref name="buffer"/>.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_receive_from_board")]
    public static extern nuint ReceiveFromBoard([Out] byte[] buffer, nuint capacity);
}
