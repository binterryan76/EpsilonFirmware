using EpsilonCore.Commands;
using EpsilonCore.Commands.Macros;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using GenericHelpers;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Tests for <see cref="HomingMacros"/>: which endstops home which axes.
/// </summary>
public class HomingMacrosTests
{
    /// <summary>
    /// A SCARA arm's endstops home its actuators, so homing either of its axes homes both joints.
    /// </summary>
    [Fact]
    public void HomingOneScaraAxisHomesBothJoints()
    {
        MachineStatePredicted machine = TestMachines.Build(TestMachines.ScaraWithEndstopsSetupCommands());

        foreach (uint axis in (uint[])[0, 1])
        {
            Result<IReadOnlyList<ICommand>> commands = HomingMacros.Home(machine, [axis], []);
            Assert.True(commands.IsSuccess, commands.IsError ? commands.Exception.Message : null);
            MoveIntoEndstopsCommand homing = Assert.IsType<MoveIntoEndstopsCommand>(Assert.Single(commands.Value!));
            Assert.Equal<uint>([0, 1], homing.EndstopIdsToHomeTo);
        }
    }

    /// <summary>
    /// Homing everything homes each kinematics that has endstops, and an axis without an endstop can't be homed.
    /// </summary>
    [Fact]
    public void HomeAllHomesAxesWithEndstopsAndRefusesAxesWithout()
    {
        // The SCARA arm here has no endstops; Z has endstop 0.
        MachineStatePredicted machine = TestMachines.Build(TestMachines.ScaraWithZSetupCommands());

        Result<IReadOnlyList<ICommand>> all = HomingMacros.HomeAll(machine);
        Assert.True(all.IsSuccess, all.IsError ? all.Exception.Message : null);
        MoveIntoEndstopsCommand homing = Assert.IsType<MoveIntoEndstopsCommand>(Assert.Single(all.Value!));
        Assert.Equal<uint>([0], homing.EndstopIdsToHomeTo);

        Assert.True(HomingMacros.Home(machine, [0], []).IsError);
        Assert.True(HomingMacros.Home(machine, [99], []).IsError);
    }
}
