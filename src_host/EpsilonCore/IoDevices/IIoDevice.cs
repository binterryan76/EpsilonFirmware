using EpsilonCore.Boards;

namespace EpsilonCore.IoDevices;

/// <summary>
/// What every kind of <see cref="IoDevice"/> has.
/// </summary>
public interface IIoDevice
{
    /// <summary>
    /// The device's type and id, its key in <see cref="Machines.Entities.IoDevices"/>.
    /// </summary>
    IoDeviceKey Key { get; }

    /// <summary>
    /// Name used in messages about the device, such as "Hotend Fan".
    /// </summary>
    string Name { get; }

    /// <summary>
    /// The pin the device is on. It must have been added with <see cref="Commands.SetupCommands.AddPinCommand"/>;
    /// <see cref="Commands.SetupCommands.AddIoDeviceCommand"/> replaces it with the machine's copy.
    /// </summary>
    IPin Pin { get; }
}
