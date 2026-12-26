namespace EpsilonCore.IoDevices;

/// <summary>
/// Identifies an <see cref="IoDevice"/> in <see cref="Machines.Entities.IoDevices"/>. Ids are chosen by whoever adds
/// the device and are unique within a type, so a machine can have fan 0 and LED 0.
/// </summary>
/// <param name="Type">What the device is for.</param>
/// <param name="Id">The device's id among the devices of its <paramref name="Type"/>.</param>
public readonly record struct IoDeviceKey(IoDeviceType Type, uint Id)
{
    /// <summary>
    /// Describes the key for messages, such as <c>Fan 0</c>.
    /// </summary>
    /// <returns>The type and the id.</returns>
    public override string ToString() => $"{Type} {Id}";
}
