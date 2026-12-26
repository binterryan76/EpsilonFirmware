using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.IoDevices;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Tests.Fakes;
using GenericHelpers;

namespace EpsilonCore.Tests.Boards;

/// <summary>
/// Tests for <see cref="BoardIdentity"/> and pins added by name.
/// </summary>
public class BoardIdentityTests
{
    /// <summary>
    /// The host and the desktop firmware were built for the same firmware version.
    /// </summary>
    [Fact]
    public void HostExpectsTheFirmwaresVersion()
    {
        Assert.Equal(Constants.FIRMWARE_VERSION, NativeBoard.FirmwareVersion());
        Assert.True(TestMachines.Identity().CheckCompatible().IsSuccess);
    }

    /// <summary>
    /// A board with another protocol.def or firmware version is refused, with a message saying what differs.
    /// </summary>
    [Fact]
    public void MismatchedBoardsAreRefused()
    {
        BoardIdentity identity = TestMachines.Identity();

        Result otherSchema = (identity with { SchemaHash = identity.SchemaHash ^ 1 }).CheckCompatible();
        Result otherVersion = (identity with { FirmwareVersion = identity.FirmwareVersion + 1 }).CheckCompatible();

        Assert.Contains("protocol.def", otherSchema.Exception!.Message);
        Assert.Contains("firmware version", otherVersion.Exception!.Message);
    }

    /// <summary>
    /// A pin is added by the board's name for it (in any case) and gets the board's id for it; an endstop's input added
    /// after it uses that id.
    /// </summary>
    [Fact]
    public void PinsAreAddedByName()
    {
        MachineStatePredicted machine = Plan(TestMachines.Empty(),
            new AddBoardCommand(TestMachines.Board()),
            new AddPinCommand(new Pin("gpio7", "Endstop", boardId: 0, isOutput: false, isDigital: true)),
            new AddIoDeviceCommand(new DigitalInput(new IoDeviceKey(IoDeviceType.Endstop, 0), "X Endstop",
                new Pin("GPIO7", "Endstop", boardId: 0, isOutput: false, isDigital: true))),
            new AddEndstopCommand(new Endstop("X Endstop", new IoDeviceKey(IoDeviceType.Endstop, 0), isMinEndstop: true)));

        Pin pin = machine.Entities.Pins.Values.Single();
        Assert.Equal("GPIO7", pin.BoardPinName);
        Assert.Equal(7, pin.BoardsPinId);
        Assert.Equal(7, machine.Entities.IoDevices.Values.Single().Pin.BoardsPinId);
    }

    /// <summary>
    /// Unknown pins, pins that can't do what they're added for, inputs on pins that weren't added and endstops on
    /// inputs that weren't added are refused.
    /// </summary>
    [Fact]
    public void InvalidPinsAreRefused()
    {
        MachineStatePredicted machine = Plan(TestMachines.Empty(), new AddBoardCommand(TestMachines.Board()));

        Assert.Contains("no pin named", Refusal(machine, new AddPinCommand(new Pin("PA3", "Fan", 0, isOutput: true, isDigital: true))));
        Assert.Contains("AnalogInput", Refusal(machine, new AddPinCommand(new Pin("GPIO4", "Thermistor", 0, isOutput: false, isDigital: false))));
        Assert.Contains("hasn't been added", Refusal(machine, new AddIoDeviceCommand(new DigitalInput(
            new IoDeviceKey(IoDeviceType.Endstop, 0), "X Endstop", new Pin("GPIO7", "Endstop", 0, isOutput: false, isDigital: true)))));
        Assert.Contains("hasn't been added", Refusal(machine, new AddEndstopCommand(new Endstop("X Endstop",
            new IoDeviceKey(IoDeviceType.Endstop, 0), isMinEndstop: true))));
    }

    /// <summary>
    /// Plans commands that must succeed.
    /// </summary>
    /// <param name="machine">The starting machine.</param>
    /// <param name="commands">The commands.</param>
    /// <returns>The machine after them.</returns>
    private static MachineStatePredicted Plan(MachineStatePredicted machine, params ICommand[] commands)
    {
        foreach (ICommand command in commands)
        {
            QueuedCommand queued = command.EnqueueCommandSpecific(machine);
            Assert.True(queued.ErrorLevel == ErrorLevel.Success, $"{command.Description}: {queued.DisplayMessage}");
            machine = queued.ResultantMachine!;
        }
        return machine;
    }

    /// <summary>
    /// Plans a command that must be refused.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="command">The command.</param>
    /// <returns>Why it was refused.</returns>
    private static string Refusal(MachineStatePredicted machine, ICommand command)
    {
        QueuedCommand queued = command.EnqueueCommandSpecific(machine);
        Assert.Equal(ErrorLevel.Error, queued.ErrorLevel);
        return queued.DisplayMessage;
    }
}
