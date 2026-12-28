using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using GenericHelpers;
using Microsoft.Win32;

namespace EpsilonCore.Communication;

/// <summary>
/// Finds the serial port of a USB CDC device by its USB serial number. On Windows the number names the USB device
/// (<c>USB\VID_2E8A&amp;PID_000A\50444672A0B5CF1C</c>) and the port is on its interface, a child device with a made-up
/// name, so the child is found through the configuration manager; on Linux it is in <c>/dev/serial/by-id</c>.
/// </summary>
internal static class UsbSerialPorts
{
    /// <summary>
    /// The configuration manager's success code.
    /// </summary>
    private const int CR_SUCCESS = 0;

    /// <summary>
    /// The longest device instance id.
    /// </summary>
    private const int MAX_DEVICE_ID_LEN = 200;

    /// <summary>
    /// Where Windows keeps its USB devices.
    /// </summary>
    private const string USB_ENUM_KEY = @"SYSTEM\CurrentControlSet\Enum\USB";

    /// <summary>
    /// Finds the port of the plugged-in USB device with a serial number.
    /// </summary>
    /// <param name="serialNumber">The USB serial number; case is ignored.</param>
    /// <returns>The port's name (<c>COM5</c>, <c>/dev/ttyACM0</c>), or why none was found.</returns>
    public static Result<string> FindPort(string serialNumber)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return FindPortWindows(serialNumber);
            if (OperatingSystem.IsLinux())
                return FindPortLinux(serialNumber);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new IOException($"The USB devices couldn't be read: {ex.Message}", ex);
        }
        return new PlatformNotSupportedException("Finding a port by its USB serial number works only on Windows and Linux.");
    }

    /// <summary>
    /// Finds the port on Windows: each present USB device named by the serial number, then its own port or its
    /// interfaces' ports.
    /// </summary>
    /// <param name="serialNumber">The USB serial number.</param>
    /// <returns>The port's name, or why none was found.</returns>
    [SupportedOSPlatform("windows")]
    private static Result<string> FindPortWindows(string serialNumber)
    {
        using RegistryKey? usb = Registry.LocalMachine.OpenSubKey(USB_ENUM_KEY);
        if (usb is null)
            return new IOException("Windows lists no USB devices.");
        bool seen = false;
        foreach (string device in usb.GetSubKeyNames())
        {
            using RegistryKey? deviceKey = usb.OpenSubKey(device);
            string? instance = deviceKey?.GetSubKeyNames()
                .FirstOrDefault(name => string.Equals(name, serialNumber, StringComparison.OrdinalIgnoreCase));
            if (instance is null)
                continue;
            seen = true;
            // Only a present device can be located; one that was plugged in before is still in the registry.
            if (CM_Locate_DevNodeW(out uint node, $@"USB\{device}\{instance}", 0) != CR_SUCCESS)
                continue;
            if (PortName($@"USB\{device}\{instance}") is string own)
                return own;
            for (int result = CM_Get_Child(out uint child, node, 0); result == CR_SUCCESS; result = CM_Get_Sibling(out child, child, 0))
                if (DeviceId(child) is string childId && PortName(childId) is string port)
                    return port;
        }
        return new IOException(seen
            ? $"The USB device with serial number '{serialNumber}' isn't plugged in, or has no serial port."
            : $"No USB device with serial number '{serialNumber}' has been plugged in.");
    }

    /// <summary>
    /// The port name Windows gave a device.
    /// </summary>
    /// <param name="instanceId">The device's instance id.</param>
    /// <returns>The port's name, or null if the device has none.</returns>
    [SupportedOSPlatform("windows")]
    private static string? PortName(string instanceId)
    {
        using RegistryKey? parameters = Registry.LocalMachine.OpenSubKey(
            $@"SYSTEM\CurrentControlSet\Enum\{instanceId}\Device Parameters");
        return parameters?.GetValue("PortName") is string { Length: > 0 } port ? port : null;
    }

    /// <summary>
    /// A device's instance id.
    /// </summary>
    /// <param name="node">The device's node.</param>
    /// <returns>Its instance id, or null if it can't be read.</returns>
    private static string? DeviceId(uint node)
    {
        char[] buffer = new char[MAX_DEVICE_ID_LEN + 1];
        if (CM_Get_Device_IDW(node, buffer, buffer.Length, 0) != CR_SUCCESS)
            return null;
        int length = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, length < 0 ? buffer.Length : length);
    }

    /// <summary>
    /// Finds the port on Linux, from udev's links named by vendor, product and serial number.
    /// </summary>
    /// <param name="serialNumber">The USB serial number.</param>
    /// <returns>The port's path, or why none was found.</returns>
    private static Result<string> FindPortLinux(string serialNumber)
    {
        const string byId = "/dev/serial/by-id";
        if (!Directory.Exists(byId))
            return new IOException("No USB serial devices are plugged in.");
        foreach (string link in Directory.GetFiles(byId))
        {
            string name = Path.GetFileName(link);
            if (!name.Contains($"_{serialNumber}-if", StringComparison.OrdinalIgnoreCase))
                continue;
            FileSystemInfo? target = File.ResolveLinkTarget(link, returnFinalTarget: true);
            return target?.FullName ?? link;
        }
        return new IOException($"No USB serial device with serial number '{serialNumber}' is plugged in.");
    }

    /// <summary>
    /// Finds a present device by its instance id.
    /// </summary>
    /// <param name="node">The device's node.</param>
    /// <param name="deviceId">The instance id.</param>
    /// <param name="flags">0: only present devices.</param>
    /// <returns><see cref="CR_SUCCESS"/> or an error code.</returns>
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Locate_DevNodeW(out uint node, string deviceId, int flags);

    /// <summary>
    /// A device's first child.
    /// </summary>
    /// <param name="child">The child's node.</param>
    /// <param name="node">The device's node.</param>
    /// <param name="flags">0.</param>
    /// <returns><see cref="CR_SUCCESS"/> or an error code (no children).</returns>
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_Child(out uint child, uint node, int flags);

    /// <summary>
    /// A device's next sibling.
    /// </summary>
    /// <param name="sibling">The sibling's node.</param>
    /// <param name="node">The device's node.</param>
    /// <param name="flags">0.</param>
    /// <returns><see cref="CR_SUCCESS"/> or an error code (no more siblings).</returns>
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_Sibling(out uint sibling, uint node, int flags);

    /// <summary>
    /// A device's instance id.
    /// </summary>
    /// <param name="node">The device's node.</param>
    /// <param name="buffer">Receives the id, null-terminated.</param>
    /// <param name="length">The buffer's length in characters.</param>
    /// <param name="flags">0.</param>
    /// <returns><see cref="CR_SUCCESS"/> or an error code.</returns>
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Get_Device_IDW(uint node, [Out] char[] buffer, int length, int flags);
}
