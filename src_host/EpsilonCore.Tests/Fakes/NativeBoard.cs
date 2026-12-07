using System.Runtime.InteropServices;

namespace EpsilonCore.Tests.Fakes;

/// <summary>
/// The real MCU firmware core (<c>src_mcu</c>), built by CMake as the desktop DLL <c>epsilon_mcu_desktop</c> and
/// copied next to the tests by the <c>BuildMcuDesktop</c> target in <c>EpsilonCore.Tests.csproj</c>.
/// Declarations match <c>src_mcu/ports/desktop/epsilon_desktop.h</c>. The DLL simulates one board per process and
/// is not thread safe. <see cref="FakeBoard"/> switches to it in stage 2 of "Communication protocol v2".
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
    public const int EXPECTED_ABI_VERSION = 1;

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
