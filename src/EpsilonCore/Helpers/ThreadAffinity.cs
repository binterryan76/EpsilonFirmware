using System.Runtime.InteropServices;

namespace EpsilonCore.Helpers;

/// <summary>
/// Pins the calling thread to one logical processor, on Windows and Linux.
/// In .NET each managed thread runs on its own operating system thread, so the pin lasts for the thread's life.
/// </summary>
internal static class ThreadAffinity
{
    /// <summary>
    /// Pins the calling thread to a logical processor.
    /// </summary>
    /// <param name="processor">Index of the logical processor, from 0. Must be below 64.</param>
    /// <returns><see cref="GenericHelpers.Result.Success"/> if the thread was pinned, otherwise why it wasn't.</returns>
    public static GenericHelpers.Result TryPinCurrentThread(int processor)
    {
        if (processor is < 0 or >= 64 || processor >= Environment.ProcessorCount)
            return new ArgumentOutOfRangeException(nameof(processor), $"Can't pin to logical processor {processor}.");

        ulong mask = 1UL << processor;
        try
        {
            if (OperatingSystem.IsWindows())
                return SetThreadAffinityMask(GetCurrentThread(), (nuint)mask) != 0
                    ? GenericHelpers.Result.Success
                    : new InvalidOperationException($"SetThreadAffinityMask failed with error {Marshal.GetLastPInvokeError()}.");

            if (OperatingSystem.IsLinux())
                return sched_setaffinity(0, sizeof(ulong), ref mask) == 0
                    ? GenericHelpers.Result.Success
                    : new InvalidOperationException($"sched_setaffinity failed with error {Marshal.GetLastPInvokeError()}.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return ex;
        }

        return new PlatformNotSupportedException("Pinning threads is only supported on Windows and Linux.");
    }

    /// <summary>
    /// Returns a handle to the calling thread (Windows).
    /// </summary>
    /// <returns>A pseudo handle that means "the calling thread".</returns>
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    /// <summary>
    /// Sets which processors a thread may run on (Windows).
    /// </summary>
    /// <param name="thread">The thread.</param>
    /// <param name="mask">One bit per logical processor.</param>
    /// <returns>The previous mask, or 0 on failure.</returns>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint SetThreadAffinityMask(nint thread, nuint mask);

    /// <summary>
    /// Sets which processors a thread may run on (Linux).
    /// </summary>
    /// <param name="pid">0 for the calling thread.</param>
    /// <param name="cpuSetSize">Size of <paramref name="mask"/> in bytes.</param>
    /// <param name="mask">One bit per logical processor.</param>
    /// <returns>0 on success, -1 on failure.</returns>
    [DllImport("libc", SetLastError = true)]
    private static extern int sched_setaffinity(int pid, nint cpuSetSize, ref ulong mask);
}
