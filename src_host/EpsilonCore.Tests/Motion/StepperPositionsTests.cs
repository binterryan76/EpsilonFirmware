using EpsilonCore.Commands;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Planning;
using EpsilonMotion;
using EpsilonProtocol;
using UnitsNet;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Tests for <see cref="StepperPositions"/>: the host counts board steppers' positions in substeps, so a command can
/// end between microsteps.
/// </summary>
public class StepperPositionsTests
{
    /// <summary>
    /// Microsteps per radian of the test SCARA's motors (200 steps, 16 microsteps).
    /// </summary>
    private const double MICROSTEPS_PER_RADIAN = 200 * 16 / (2 * Math.PI);

    /// <summary>
    /// A <c>MOVE</c> that ends between microsteps adds its exact substeps to the count, and the next one carries on
    /// from there.
    /// </summary>
    [Fact]
    public void MovesEndingBetweenMicrostepsAreCountedExactly()
    {
        Dictionary<(uint, byte), long> counts = [];
        StepperPositions.Track(counts, Message(nameof(CommandCode.CONFIG_STEPPER), (byte)0, (byte)10, (byte)11,
            (byte)255, false, false, 0UL, 0UL, 0UL));
        StepperPositions.Track(counts, Move(1000, [(500, 300, 1000), (500, 100, 0)]));
        Assert.Equal(400, counts[(TestMachines.COMMUNICATOR_ID, 0)]);

        StepperPositions.Track(counts, Move(1000, [(1000, -150, 0)]));
        Assert.Equal(250, counts[(TestMachines.COMMUNICATOR_ID, 0)]);
    }

    /// <summary>
    /// Homing results are in microsteps and are added to the count in substeps.
    /// </summary>
    [Fact]
    public void HomingAddsWholeMicrostepsInSubsteps()
    {
        Dictionary<(uint, byte), long> counts = new() { [(TestMachines.COMMUNICATOR_ID, 1)] = 10 };
        byte[] result = CommunicationSchema.EncodeResult(nameof(CommandCode.MOVE_INTO_ENDSTOPS),
            SchemaValue.Group([[(byte)TestMachines.ENDSTOP_PIN_DISTAL, true, (byte)1, -3L]])).Value!;
        StepperPositions.TrackHoming(counts, new Dictionary<uint, CommandOutcome>
        {
            [TestMachines.COMMUNICATOR_ID] = new(TestMachines.COMMUNICATOR_ID, 0, CommandOutcomeStatus.Success, 0, [.. result]),
        });

        Assert.Equal(10 - (3 * CurveFitter.SUBSTEPS_PER_MICROSTEP), counts[(TestMachines.COMMUNICATOR_ID, 1)]);
    }

    /// <summary>
    /// Putting a stepper part of a microstep from where the axes put it moves its actuator by that fraction.
    /// </summary>
    [Fact]
    public void ApplyMovesActuatorsByFractionsOfAMicrostep()
    {
        MachineStatePredicted machine = TestMachines.ScaraWithDrivers();
        (uint, byte) proximal = (TestMachines.COMMUNICATOR_ID, 0);
        Dictionary<(uint, byte), double> positions = new() { [proximal] = StepperPositions.HostSubsteps(machine).Value![proximal] + 64 };

        MachineStatePredicted applied = StepperPositions.Apply(machine, positions).Value!;

        double before = ProximalAngle(machine).Radians * MICROSTEPS_PER_RADIAN;
        double after = ProximalAngle(applied).Radians * MICROSTEPS_PER_RADIAN;
        Assert.Equal(0.25, after - before, 1e-6);
    }

    /// <summary>
    /// Finds the SCARA's proximal joint angle from its axes.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The angle.</returns>
    private static Angle ProximalAngle(MachineStatePredicted machine)
    {
        CompositeKinematicSystem kinematics = machine.MotionSystem.CompositeKinematicSystem;
        IReadOnlyList<Length?> positions = [.. kinematics.GetAxesLinear(machine.Entities).Select(axis => axis.Pos)];
        return kinematics.InverseKinematics(positions, []).Value!.Item2[0]!.Value;
    }

    /// <summary>
    /// Encodes a <c>MOVE</c> of board stepper 0.
    /// </summary>
    /// <param name="duration">Its duration in ticks.</param>
    /// <param name="segments">Its segments: ticks, end position and end velocity.</param>
    /// <returns>The message.</returns>
    private static BoardMessage Move(ulong duration, (ulong Ticks, long Position, long Velocity)[] segments) =>
        Message(nameof(CommandCode.MOVE), duration, (byte)1,
            SchemaValue.Group([.. segments.Select(segment => new SchemaValue[] { segment.Ticks, segment.Position, segment.Velocity })]));

    /// <summary>
    /// Encodes a message for the test board.
    /// </summary>
    /// <param name="name">The message's name.</param>
    /// <param name="values">Its values.</param>
    /// <returns>The message.</returns>
    private static BoardMessage Message(string name, params SchemaValue[] values) =>
        BoardMessage.Encode(TestMachines.COMMUNICATOR_ID, name, values).Value!;
}
