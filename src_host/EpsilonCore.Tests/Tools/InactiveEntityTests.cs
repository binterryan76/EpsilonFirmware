using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.TestCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using EpsilonProtocol;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Tools;

/// <summary>
/// Inactive entities (<see cref="MachineStatePredicted.InactiveEntities"/>) and
/// <see cref="SetEntitiesActiveCommand"/> on a homed SCARA machine with a Z axis, without an engine: what inherits
/// inactivity, what deactivating and reactivating send, and which commands planning refuses.
/// </summary>
public class InactiveEntityTests
{
    /// <summary>
    /// The Z motor's key.
    /// </summary>
    private static readonly EntityKey ZMotor = new ActuatorLinearKey(0);

    /// <summary>
    /// The machine's board's key.
    /// </summary>
    private static readonly EntityKey TheBoard = new BoardKey(0);

    /// <summary>
    /// A board's key makes everything on it inactive; a motor's key makes only it (and what refers to it) inactive.
    /// </summary>
    [Fact]
    public void InactivityIsInherited()
    {
        MachineStatePredicted machine = Machine();

        MachineStatePredicted boardOff = machine with { InactiveEntities = [TheBoard] };
        MachineStatePredicted motorOff = machine with { InactiveEntities = [ZMotor] };

        Assert.True(boardOff.IsInactive(new ZProbeKey(0)));
        Assert.True(boardOff.IsInactive(ZMotor));
        Assert.Equal([TestMachines.COMMUNICATOR_ID], boardOff.InactiveCommunicators);
        Assert.Empty(boardOff.ActiveBoards);
        Assert.True(motorOff.IsInactive(ZMotor));
        Assert.False(motorOff.IsInactive(new ZProbeKey(0)));
        Assert.Empty(motorOff.InactiveCommunicators);
        Assert.False(machine.IsInactive(ZMotor));
    }

    /// <summary>
    /// Deactivating the Z motor disables its stepper and unhomes Z, leaving the SCARA axes homed; reactivating it sends
    /// nothing (the board enables steppers when they move) and Z stays unhomed.
    /// </summary>
    [Fact]
    public void DeactivatingAMotorDisablesItAndUnhomesItsAxis()
    {
        MachineStatePredicted machine = Machine();

        QueuedCommand off = new SetEntitiesActiveCommand([ZMotor], Active: false).EnqueueCommandSpecific(machine);

        Assert.Equal(ErrorLevel.Success, off.ErrorLevel);
        Assert.Equal([nameof(CommandCode.SET_MOTORS_ENABLED)], off.Messages.Select(message => message.Definition.Name));
        MachineStatePredicted after = off.ResultantMachine!;
        Assert.Null(after.Entities.AxesLinear[TestMachines.Z_AXIS].Pos);
        Assert.NotNull(after.Entities.AxesLinear[0].Pos);
        Assert.Empty(SetEntitiesActiveCommand.DetachedCommunicators(off));

        QueuedCommand on = new SetEntitiesActiveCommand([ZMotor], Active: true).EnqueueCommandSpecific(after);
        Assert.Equal(ErrorLevel.Success, on.ErrorLevel);
        Assert.Empty(on.Messages);
        Assert.Empty(on.ResultantMachine!.InactiveEntities);
    }

    /// <summary>
    /// Deactivating the board detaches it; reactivating it reattaches it and sends the setup of everything on it again,
    /// pins and steppers first.
    /// </summary>
    [Fact]
    public void ReactivatingABoardSetsItUpAgain()
    {
        MachineStatePredicted machine = Machine();

        QueuedCommand off = new SetEntitiesActiveCommand([TheBoard], Active: false).EnqueueCommandSpecific(machine);
        QueuedCommand on = new SetEntitiesActiveCommand([TheBoard], Active: true).EnqueueCommandSpecific(off.ResultantMachine!);

        Assert.Equal([TestMachines.COMMUNICATOR_ID], SetEntitiesActiveCommand.DetachedCommunicators(off));
        Assert.Equal(ErrorLevel.Success, on.ErrorLevel);
        Assert.Equal([TestMachines.COMMUNICATOR_ID], SetEntitiesActiveCommand.ReattachedCommunicators(on));
        List<string> names = [.. on.Messages.Select(message => message.Definition.Name)];
        Assert.Equal(3, names.Count(name => name == nameof(CommandCode.CONFIG_STEPPER)));
        Assert.Contains(nameof(CommandCode.CONFIG_STOP_TAIL), names);
    }

    /// <summary>
    /// Planning refuses a command that sends to an inactive board, names an inactive probe, or moves an axis whose
    /// motor is inactive, but plans moves of other axes and the command that reactivates them.
    /// </summary>
    [Fact]
    public void PlanningRefusesCommandsThatUseInactiveEntities()
    {
        MachineStatePredicted machine = Machine();

        Assert.Equal(PlanStepKind.Planned, Plan(machine, DwellCommandForBoard()).Kind);
        PlanStep blink = Plan(machine with { InactiveEntities = [TheBoard] }, DwellCommandForBoard());
        Assert.Equal(PlanStepKind.Invalid, blink.Kind);
        Assert.Contains("inactive", blink.Error);
        Assert.Equal(PlanStepKind.Invalid, Plan(machine with { InactiveEntities = [new ZProbeKey(0)] }, new ProbeCommand(0)).Kind);

        MachineStatePredicted motorOff = machine with { InactiveEntities = [ZMotor] };
        PlanStep moveZ = Plan(motorOff, Move(TestMachines.Z_AXIS, 5));
        Assert.Equal(PlanStepKind.Invalid, moveZ.Kind);
        Assert.Contains("Z Motor", moveZ.Error);
        Assert.Equal(PlanStepKind.Planned, Plan(motorOff, Move(0, 30)).Kind);
        Assert.Equal(PlanStepKind.Planned, Plan(motorOff, new SetEntitiesActiveCommand([ZMotor], Active: true)).Kind);
    }

    /// <summary>
    /// A command that sends to the machine's board: a blink of a pin on it.
    /// </summary>
    /// <returns>The command.</returns>
    private static BlinkPinCommand DwellCommandForBoard() => new(0, 1, Duration.FromMilliseconds(10), Duration.FromMilliseconds(10));

    /// <summary>
    /// Plans one command.
    /// </summary>
    /// <param name="machine">The machine it is planned on.</param>
    /// <param name="command">The command.</param>
    /// <returns>The plan step.</returns>
    private static PlanStep Plan(MachineStatePredicted machine, ICommand command) =>
        new MotionPlanner(machine) { EncodeMoves = false }.Plan(command);

    /// <summary>
    /// A move of one linear axis.
    /// </summary>
    /// <param name="axis">The axis's id.</param>
    /// <param name="mm">Its target in mm.</param>
    /// <returns>The move.</returns>
    private static MoveCommand Move(uint axis, double mm) =>
        MoveCommand.New(ImmutableDictionary<uint, Length>.Empty.Add(axis, Length.FromMillimeters(mm)),
            Speed.FromMillimetersPerSecond(5)).Value!;

    /// <summary>
    /// The homed SCARA machine with a Z axis and probe.
    /// </summary>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted Machine() => TestMachines.Build(TestMachines.ScaraWithZSetupCommands());
}
