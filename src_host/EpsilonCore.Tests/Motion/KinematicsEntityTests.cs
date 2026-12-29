using EpsilonCore.Actuator;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Extrusion;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Kinematics as entities (<see cref="KinematicsDefinition"/> in <see cref="Entities.Kinematics"/>), with the
/// <see cref="CompositeKinematicSystem"/> built from them, on the homed SCARA machine with a Z axis (kinematics 0 the
/// SCARA arm, kinematics 1 Z).
/// </summary>
public class KinematicsEntityTests
{
    /// <summary>
    /// Each kinematics is stored as an entity with its key, and the composite system lists them, their actuators and
    /// their axes in id order. A kinematics' setup command recreates it with its id.
    /// </summary>
    [Fact]
    public void KinematicsAreEntities()
    {
        MachineStatePredicted machine = TestMachines.Build(TestMachines.ScaraWithZSetupCommands());
        CompositeKinematicSystem system = machine.MotionSystem.CompositeKinematicSystem;

        Assert.Equal([0u, 1u], machine.Entities.Kinematics.Keys.Order());
        Assert.Contains(new KinematicsKey(1), machine.Entities.Keys);
        Assert.IsType<KinematicsLinear>(((KinematicsDefinition)machine.Entities.Find(new KinematicsKey(1)).Value!).Kinematics);
        Assert.Equal([0u, 1u], system.KinematicsIds);
        Assert.Equal([0u], system.ActuatorIdsLinear);
        Assert.Equal([0u, 1u], system.ActuatorIdsRotational);
        Assert.Equal([0u, 1u, TestMachines.Z_AXIS], system.AxisIdsLinear);
        Assert.Same(machine.Entities.ActuatorsLinear[0], system.ActuatorsLinear[0]);

        AddKinematicsCommand recreated = Assert.IsType<AddKinematicsCommand>(EntitySetup.ToSetupCommand(machine.Entities, new KinematicsKey(1)).Value);
        Assert.Equal(1u, recreated.Id);
        Assert.Equal([TestMachines.Z_AXIS], recreated.AxisIdsLinear);
    }

    /// <summary>
    /// A kinematics refers to its actuators, so it is inactive when one of them is.
    /// </summary>
    [Fact]
    public void KinematicsWithAnInactiveActuatorAreInactive()
    {
        MachineStatePredicted machine = TestMachines.Build(TestMachines.ScaraWithZSetupCommands()) with
        {
            InactiveEntities = [new ActuatorLinearKey(0)],
        };

        Assert.True(machine.IsInactive(new KinematicsKey(1)));
        Assert.False(machine.IsInactive(new KinematicsKey(0)));
    }

    /// <summary>
    /// Adding a kinematics builds the composite system again and keeps its compensations; an id in use is refused.
    /// </summary>
    [Fact]
    public void AddingKinematicsKeepsCompensations()
    {
        List<ICommand> setup = [.. TestMachines.ScaraWithZSetupCommands()];
        int z = setup.FindIndex(command => command is AddKinematicsCommand { Kinematics: KinematicsLinear });
        AddKinematicsCommand addZ = (AddKinematicsCommand)setup[z];
        setup.Insert(z, new SetAxisPositionsCommand(
            ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(5)), ImmutableDictionary<uint, Angle>.Empty));
        setup.RemoveRange(z + 1, setup.Count - z - 1);
        MachineStatePredicted beforeZ = TestMachines.Build(setup);
        Assert.NotEqual(Length.Zero, beforeZ.MotionSystem.CompositeKinematicSystem.ProgramOffsets.Linear[0]);

        QueuedCommand added = addZ.EnqueueCommandSpecific(beforeZ);
        QueuedCommand clash = (addZ with { Id = 0 }).EnqueueCommandSpecific(beforeZ);

        Assert.Equal(ErrorLevel.Success, added.ErrorLevel);
        Assert.Equal(beforeZ.MotionSystem.CompositeKinematicSystem.Compensations, added.ResultantMachine!.MotionSystem.CompositeKinematicSystem.Compensations);
        Assert.Equal(ErrorLevel.Error, clash.ErrorLevel);
        Assert.Contains("Kinematics 0 is already in use", clash.DisplayMessage);
    }

    /// <summary>
    /// An extruder's kinematics is an entity of the extruder: it names it, refers to it, and has no setup command of
    /// its own, since the extruder's recreates it.
    /// </summary>
    [Fact]
    public void ExtruderKinematicsBelongToTheExtruder()
    {
        MachineStatePredicted machine = TestMachines.Build(
        [
            .. TestMachines.ScaraWithEndstopsSetupCommands(withDrivers: true),
            new AddLinearAxisCommand(new AxisLinear("E", KinematicSystemId: 0,
                PosMin: Length.FromMillimeters(-1000), PosMax: Length.FromMillimeters(1000))),
            new AddActuatorLinearCommand(new StepperMotorLinear(0, "Extruder Motor", 0, 200, 16,
                Speed.FromMillimetersPerSecond(100), Speed.FromMillimetersPerSecond(50), Speed.FromMillimetersPerSecond(10),
                Acceleration.FromMillimetersPerSecondSquared(5000), Length.FromMillimeters(8))),
            new AddExtruderCommand(new Extruder("E", AxisId: 2, ActuatorId: 0)),
        ]);

        KinematicsDefinition extruders = machine.Entities.Kinematics.Values.Single(definition => definition.Kinematics is KinematicsExtruder);
        Assert.Equal(0u, extruders.ExtruderId);
        Assert.Contains(new ExtruderKey(0), machine.Entities.References(new KinematicsKey(extruders.Id)));
        Assert.IsType<InvalidOperationException>(EntitySetup.ToSetupCommand(machine.Entities, new KinematicsKey(extruders.Id)).Exception);
        Assert.True(machine.Entities.IsExtrusionAxis(2));
    }
}
