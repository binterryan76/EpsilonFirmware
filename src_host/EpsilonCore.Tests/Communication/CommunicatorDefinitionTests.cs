using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using GenericHelpers;

namespace EpsilonCore.Tests.Communication;

/// <summary>
/// Tests for <see cref="CommunicatorDefinition"/>s as entities: <see cref="AddCommunicatorDefinitionCommand"/>, boards
/// referring to them, how they compare and finding a USB device that isn't there.
/// </summary>
public class CommunicatorDefinitionTests
{
    /// <summary>
    /// A definition is stored under its id and found by its <see cref="CommunicatorKey"/>, and the board refers to it.
    /// </summary>
    [Fact]
    public void BoardsReferToTheirCommunicator()
    {
        MachineStatePredicted machine = TestMachines.Build(TestMachines.AddBoard());

        Assert.Equal(TestMachines.Communicator, machine.Entities.Communicators[TestMachines.COMMUNICATOR_ID]);
        Assert.Equal(TestMachines.Communicator, machine.Entities.Find(new CommunicatorKey(TestMachines.COMMUNICATOR_ID)).Value);
        Assert.Equal([new CommunicatorKey(TestMachines.COMMUNICATOR_ID)], machine.Entities.References(new BoardKey(0)));
        Assert.Contains(new CommunicatorKey(TestMachines.COMMUNICATOR_ID), machine.Entities.Keys);
    }

    /// <summary>
    /// A board needs its communicator added first and can't share it with another board, and a communicator id can't
    /// be added twice.
    /// </summary>
    [Fact]
    public void CommunicatorsAreChecked()
    {
        MachineStatePredicted machine = TestMachines.Build(TestMachines.AddBoard());

        Assert.Equal(ErrorLevel.Error, new AddBoardCommand(TestMachines.Board()).EnqueueCommandSpecific(TestMachines.Empty()).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new AddBoardCommand(TestMachines.Board("Second")).EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new AddCommunicatorDefinitionCommand(
            new SerialPortDefinition(TestMachines.COMMUNICATOR_ID, "Again", "COM9")).EnqueueCommandSpecific(machine).ErrorLevel);

        QueuedCommand second = new AddCommunicatorDefinitionCommand(new SerialPortDefinition(1, "Second", "COM9")).EnqueueCommandSpecific(machine);
        Assert.Equal(ErrorLevel.Success, second.ErrorLevel);
        Board onSecond = new("Second", 1, TestMachines.Identity());
        Assert.Equal(ErrorLevel.Success, new AddBoardCommand(onSecond).EnqueueCommandSpecific(second.ResultantMachine!).ErrorLevel);
    }

    /// <summary>
    /// Serial definitions compare by value and can be exported; a custom one compares by its delegate and can't.
    /// </summary>
    [Fact]
    public void DefinitionsCompareAsData()
    {
        Func<Result<ICommunicator>> create = () => new InvalidOperationException("none");
        CommunicatorDefinition usb = new UsbSerialDefinition(0, "Pico", "50444672A0B5CF1C");

        Assert.Equal(usb, new UsbSerialDefinition(0, "Pico", "50444672A0B5CF1C"));
        Assert.NotEqual(usb, new UsbSerialDefinition(0, "Pico", "E0C9125B0D9B"));
        Assert.Equal(new CustomDefinition(0, "Fake", create), new CustomDefinition(0, "Fake", create));
        Assert.NotEqual(new CustomDefinition(0, "Fake", create), new CustomDefinition(0, "Fake", () => new InvalidOperationException("none")));
        Assert.True(usb.CanExport);
        Assert.True(((CommunicatorDefinition)new SerialPortDefinition(0, "UART", "COM3")).CanExport);
        Assert.False(((CommunicatorDefinition)new CustomDefinition(0, "Fake", create)).CanExport);
    }

    /// <summary>
    /// A USB device that was never plugged in isn't found, and says so; so is a custom definition that throws.
    /// </summary>
    [Fact]
    public void MissingBoardsAreReported()
    {
        Result<ICommunicator> usb = ((CommunicatorDefinition)new UsbSerialDefinition(0, "Nowhere", "NO-SUCH-SERIAL-0000")).CreateCommunicator();
        Result<ICommunicator> custom = ((CommunicatorDefinition)new CustomDefinition(0, "Throws",
            () => throw new InvalidOperationException("broken"))).CreateCommunicator();

        Assert.True(usb.IsError);
        Assert.Contains("NO-SUCH-SERIAL-0000", usb.Exception!.Message);
        Assert.True(custom.IsError);
        Assert.Contains("broken", custom.Exception!.Message);
    }
}
