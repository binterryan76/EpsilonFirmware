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
/// One step a simulated board made, as <c>epsilon_step</c>.
/// </summary>
/// <param name="Tick">The tick the step was due.</param>
/// <param name="StepPin">The driver's step pin.</param>
/// <param name="DirHigh">1 if the direction pin was high for the step.</param>
[StructLayout(LayoutKind.Sequential)]
public record struct NativeStep(ulong Tick, byte StepPin, byte DirHigh);

/// <summary>
/// The real MCU firmware core (<c>src_mcu</c>), built by CMake as the desktop DLL <c>epsilon_mcu_desktop</c> and
/// copied next to the tests by the <c>BuildMcuDesktop</c> target in <c>EpsilonCore.Tests.csproj</c>.
/// Declarations match <c>src_mcu/ports/desktop/epsilon_desktop.h</c>. The DLL simulates up to
/// <see cref="MAX_BOARDS"/> boards, named by handle. Its board functions are not thread safe, so callers hold
/// <see cref="BoardLock"/>; the schema and framing functions are thread safe. <see cref="FakeBoard"/> drives it.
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
    public const int EXPECTED_ABI_VERSION = 11;

    /// <summary>
    /// The most boards that can exist at once (<c>EPSILON_DESKTOP_MAX_BOARDS</c>).
    /// </summary>
    public const int MAX_BOARDS = 16;

    /// <summary>
    /// Held around every call of a board function, because the DLL keeps one current board.
    /// </summary>
    public static Lock BoardLock { get; } = new();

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
    /// Creates a simulated board. It does nothing until <see cref="Start"/>.
    /// </summary>
    /// <param name="ticksPerSecond">The rate of the board's clock.</param>
    /// <returns>The board's handle, or -1 if <see cref="MAX_BOARDS"/> already exist.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_create")]
    public static extern int Create(uint ticksPerSecond);

    /// <summary>
    /// Destroys a board, freeing its handle.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_destroy")]
    public static extern void Destroy(int board);

    /// <summary>
    /// Simulates a board power-up: clears the clock, the byte queues and the message log, then sets up the core.
    /// Simulated pins and thermometers keep their values.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="restartId">The board's new restart id.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_start")]
    public static extern void Start(int board, uint restartId);

    /// <summary>
    /// Moves the simulated board clock forward, then runs one poll of the core.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="ticks">How many ticks to advance the clock by.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_advance")]
    public static extern void Advance(int board, ulong ticks);

    /// <summary>
    /// Gets the simulated board clock.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <returns>The board clock, in ticks.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_ticks")]
    public static extern ulong Ticks(int board);

    /// <summary>
    /// Passes bytes from the host to the board.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="data">The bytes.</param>
    /// <param name="length">How many bytes of <paramref name="data"/> to pass.</param>
    /// <returns>The number of bytes the board accepted.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_send_to_board")]
    public static extern nuint SendToBoard(int board, byte[] data, nuint length);

    /// <summary>
    /// Takes bytes the board sent to the host.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="buffer">Where to put the bytes.</param>
    /// <param name="capacity">The size of <paramref name="buffer"/>.</param>
    /// <returns>The number of bytes written to <paramref name="buffer"/>.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_receive_from_board")]
    public static extern nuint ReceiveFromBoard(int board, [Out] byte[] buffer, nuint capacity);

    /// <summary>
    /// Sets a simulated digital input, such as an endstop.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="pin">The pin id.</param>
    /// <param name="level">1 for high, 0 for low.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_set_pin")]
    public static extern void SetPin(int board, byte pin, byte level);

    /// <summary>
    /// Reads a simulated output, driven by the firmware.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="pin">The pin id.</param>
    /// <param name="changes">How many times the output changed level since the board was created.</param>
    /// <returns>1 if the firmware drives the pin high, 0 if low.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_pin_output")]
    public static extern byte PinOutput(int board, byte pin, out uint changes);

    /// <summary>
    /// Sets a simulated thermometer.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="pin">The thermometer's pin id.</param>
    /// <param name="millikelvin">The temperature.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_set_temperature")]
    public static extern void SetTemperature(int board, byte pin, ulong millikelvin);

    /// <summary>
    /// Puts a simulated TMC2209 on a driver UART's line, answering on its address.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="txPin">The UART's send pin.</param>
    /// <param name="address">The driver's address, 0 to 3.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_add_tmc_driver")]
    public static extern void AddTmcDriver(int board, byte txPin, byte address);

    /// <summary>
    /// Reads a register of a simulated TMC2209.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="txPin">The UART's send pin.</param>
    /// <param name="address">The driver's address, 0 to 3.</param>
    /// <param name="register">The register, 0 to 127.</param>
    /// <param name="value">Receives the last value written to it.</param>
    /// <returns>How many times it was written; 0 if there is no such driver.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_tmc_register")]
    public static extern uint TmcRegister(int board, byte txPin, byte address, byte register, out uint value);

    /// <summary>
    /// Holds queued commands in the buffer instead of starting them.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="hold">1 to hold them.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_hold_commands")]
    public static extern void HoldCommands(int board, byte hold);

    /// <summary>
    /// Finishes the oldest buffered command at once.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <returns>1 if a command was finished, 0 if not.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_complete_next")]
    public static extern int CompleteNext(int board);

    /// <summary>
    /// Gets the number of queued commands buffered and not started.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <returns>The count.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_buffered_count")]
    public static extern uint BufferedCount(int board);

    /// <summary>
    /// Stops the board as if something on it had.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="state">The <c>RUN_STATE</c> to report.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_report_stop")]
    public static extern void ReportStop(int board, byte state);

    /// <summary>
    /// Faults the board as if it had detected a problem.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="code">The <c>FAULT</c> code.</param>
    /// <param name="entity">What faulted.</param>
    /// <param name="detail">A code-specific number, 0 if none.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_report_fault")]
    public static extern void ReportFault(int board, byte code, uint entity, long detail);

    /// <summary>
    /// Reads a stepper.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="stepper">The board's stepper (0 to 7).</param>
    /// <param name="enabled">1 if its driver is set up and enabled, else 0.</param>
    /// <param name="microstep">The steps its curves made since it was set up (not counting babysteps).</param>
    /// <param name="babysteps">The babystep microsteps it made.</param>
    /// <returns>Where its curve has got to, in substeps since it was set up.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_stepper_position")]
    public static extern long StepperPosition(int board, byte stepper, out byte enabled, out long microstep, out long babysteps);

    /// <summary>
    /// Takes the steps the board made since the last call, oldest first.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="steps">Receives the steps.</param>
    /// <param name="capacity">How many fit in <paramref name="steps"/>.</param>
    /// <param name="lost">How many steps were dropped because the board's log was full.</param>
    /// <returns>The number of steps written.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_take_steps")]
    public static extern uint TakeSteps(int board, [Out] NativeStep[] steps, uint capacity, out uint lost);

    /// <summary>
    /// Puts a queued command (timing prefix, then message) straight into the board's buffer.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="command">The command's bytes.</param>
    /// <param name="length">Their number.</param>
    /// <returns>1 if it was buffered, 0 if it didn't fit.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_inject_queued")]
    public static extern byte InjectQueued(int board, byte[] command, nuint length);

    /// <summary>
    /// Acts on an immediate message (its code, then its fields) as if it had arrived over the link.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="message">The message's bytes.</param>
    /// <param name="length">Their number.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_inject_immediate")]
    public static extern void InjectImmediate(int board, byte[] message, nuint length);

    /// <summary>
    /// Sets how far ahead of its tick the board wants each step (<c>hal::step_lead_us()</c>), as a port that times steps
    /// itself does. 0, the default, hands each step over once it is due.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="microseconds">The lead.</param>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_set_step_lead")]
    public static extern void SetStepLead(int board, uint microseconds);

    /// <summary>
    /// Gets the board's <c>RUN_STATE</c>.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <returns>The state.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_run_state")]
    public static extern byte RunState(int board);

    /// <summary>
    /// Gets the board's restart id.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <returns>The restart id.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_restart_id")]
    public static extern uint RestartId(int board);

    /// <summary>
    /// Reads the board's saved settings: what the firmware last saved to its simulated flash, kept across
    /// <see cref="Start"/> and cleared by <see cref="Create"/>.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="buffer">Receives up to <paramref name="capacity"/> bytes of them, or null.</param>
    /// <param name="capacity">The size of <paramref name="buffer"/>.</param>
    /// <param name="length">Receives their length (0 if nothing was saved).</param>
    /// <returns>How many times they were saved since the board was created.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_saved_settings")]
    public static extern uint SavedSettings(int board, [Out] byte[]? buffer, nuint capacity, out nuint length);

    /// <summary>
    /// Checks whether the firmware runs a temperature controlled fan on a pin.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="pin">The pin id.</param>
    /// <returns>1 if it does (set up by the host or from the saved settings), else 0.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_has_temperature_fan")]
    public static extern byte HasTemperatureFan(int board, byte pin);

    /// <summary>
    /// Takes the oldest message from the log of messages the board accepted.
    /// </summary>
    /// <param name="board">The board's handle.</param>
    /// <param name="buffer">Where to put the message's bytes (queued commands without their timing).</param>
    /// <param name="capacity">The size of <paramref name="buffer"/>.</param>
    /// <param name="queued">Receives 1 for a queued command, 0 for an immediate one.</param>
    /// <returns>The message's length, 0 if the log is empty, or -1 if <paramref name="buffer"/> is too small.</returns>
    [DllImport(LIBRARY, EntryPoint = "epsilon_desktop_take_received")]
    public static extern int TakeReceived(int board, [Out] byte[] buffer, nuint capacity, out byte queued);
}
