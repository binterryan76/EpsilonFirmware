using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Machines;
using GenericHelpers;

namespace EpsilonCore.Communication;

/// <summary>
/// What every communicator definition has: how to reach a board, as pure data, never a live connection. The engine
/// makes the live <see cref="ICommunicator"/> from it (<see cref="CreateCommunicator"/>), subscribes to it and opens it;
/// the live one stays on the engine's side.
/// </summary>
public interface ICommunicatorDefinition : IEntity
{
    /// <summary>
    /// True if a setup script can be written that recreates it; false for a <see cref="CustomDefinition"/>, which holds
    /// a delegate.
    /// </summary>
    public bool CanExport { get; }

    /// <summary>
    /// Finds the board and makes a communicator for it, not yet open. A new mutable object each time, so the
    /// definition stays immutable.
    /// </summary>
    /// <returns>The communicator, or why the board can't be reached (such as no port with its serial number).</returns>
    public Result<ICommunicator> CreateCommunicator();
}

/// <summary>
/// A board on USB CDC, found by its USB serial number, so a board that comes back on a different port (another COM
/// number after it re-enumerates) is still found. The RP2040 port reports its flash chip's unique id as its serial
/// number, the same id its <c>IDENTIFY</c> reports.
/// </summary>
/// <param name="Id">The communicator's id in its machine, chosen by the script: boards' messages are addressed by it
/// (<see cref="Boards.Board.CommunicatorId"/>).</param>
/// <param name="Name">The communicator's name, for messages.</param>
/// <param name="UsbSerialNumber">The USB serial number, such as <c>50444672A0B5CF1C</c> (case is ignored).</param>
/// <param name="BaudRate">The baud rate, ignored by USB CDC but not 1200, which reboots an RP2040 into its
/// bootloader.</param>
public sealed record UsbSerialDefinition(uint Id, string Name, string UsbSerialNumber, uint BaudRate = 115200)
    : ICommunicatorDefinition
{
    /// <inheritdoc/>
    public bool CanExport => true;

    /// <inheritdoc/>
    public Result<ICommunicator> CreateCommunicator()
    {
        Result<string> port = UsbSerialPorts.FindPort(UsbSerialNumber);
        if (port.IsError)
            return new IOException($"Communicator '{Name}': {port.Exception.Message}", port.Exception);
        return new SerialCommunicator(Name, BaudRate, port.Value!);
    }
}

/// <summary>
/// A board on a fixed serial port (a UART adapter, or USB CDC when the port doesn't change).
/// </summary>
/// <param name="Id"><inheritdoc cref="UsbSerialDefinition" path="/param[@name='Id']"/></param>
/// <param name="Name"><inheritdoc cref="UsbSerialDefinition" path="/param[@name='Name']"/></param>
/// <param name="PortName">The port's name, such as <c>COM5</c> or <c>/dev/ttyACM0</c>.</param>
/// <param name="BaudRate">The baud rate (ignored by USB CDC, where it must not be 1200 for an RP2040).</param>
public sealed record SerialPortDefinition(uint Id, string Name, string PortName, uint BaudRate = 115200)
    : ICommunicatorDefinition
{
    /// <inheritdoc/>
    public bool CanExport => true;

    /// <inheritdoc/>
    public Result<ICommunicator> CreateCommunicator() =>
        new SerialCommunicator(Name, BaudRate, PortName);
}

/// <summary>
/// A board reached through a delegate: a simulated board in tests, or a one-off transport. It compares by the
/// delegate (so by reference for a lambda) and can't be exported to a setup script.
/// </summary>
/// <param name="Id"><inheritdoc cref="UsbSerialDefinition" path="/param[@name='Id']"/></param>
/// <param name="Name"><inheritdoc cref="UsbSerialDefinition" path="/param[@name='Name']"/></param>
/// <param name="Create">Makes the communicator, not yet open.</param>
public sealed record CustomDefinition(uint Id, string Name, Func<Result<ICommunicator>> Create) : ICommunicatorDefinition
{
    /// <inheritdoc/>
    public bool CanExport => false;

    /// <inheritdoc/>
    public Result<ICommunicator> CreateCommunicator()
    {
        try
        {
            return Create();
        }
        catch (Exception ex)
        {
            return new InvalidOperationException($"Communicator '{Name}' couldn't be created: {ex.Message}", ex);
        }
    }
}

/// <summary>
/// How to reach a board: one of <see cref="UsbSerialDefinition"/>, <see cref="SerialPortDefinition"/> and
/// <see cref="CustomDefinition"/>, so a <c>switch</c> on it is checked for missing cases. Definitions are entities in
/// <see cref="Entities.Communicators"/> by their script-chosen id (<see cref="CommunicatorKey"/>), added with
/// <see cref="AddCommunicatorDefinitionCommand"/>, and connected by <see cref="Engine.EpsilonEngine.ConnectBoardAsync"/>;
/// a <see cref="Boards.Board"/> refers to one by its <see cref="Boards.Board.CommunicatorId"/>.
/// </summary>
public union CommunicatorDefinition(UsbSerialDefinition, SerialPortDefinition, CustomDefinition)
{
    /// <summary>
    /// The definition as its common members.
    /// </summary>
    /// <exception cref="InvalidOperationException">The definition is <c>default</c>, so it holds no record.</exception>
    public ICommunicatorDefinition Definition => Value as ICommunicatorDefinition
        ?? throw new InvalidOperationException($"This {nameof(CommunicatorDefinition)} holds no definition");

    /// <inheritdoc cref="IEntity.Id"/>
    /// <exception cref="InvalidOperationException">The definition is <c>default</c>.</exception>
    public uint Id => Definition.Id;

    /// <inheritdoc cref="IEntity.Name"/>
    /// <exception cref="InvalidOperationException">The definition is <c>default</c>.</exception>
    public string Name => Definition.Name;

    /// <inheritdoc cref="ICommunicatorDefinition.CanExport"/>
    /// <exception cref="InvalidOperationException">The definition is <c>default</c>.</exception>
    public bool CanExport => Definition.CanExport;

    /// <inheritdoc cref="ICommunicatorDefinition.CreateCommunicator"/>
    /// <exception cref="InvalidOperationException">The definition is <c>default</c>.</exception>
    public Result<ICommunicator> CreateCommunicator() => Definition.CreateCommunicator();

    /// <summary>
    /// The command that adds the definition again.
    /// </summary>
    /// <returns>The command.</returns>
    public AddCommunicatorDefinitionCommand ToSetupCommand() => new(this);
}
