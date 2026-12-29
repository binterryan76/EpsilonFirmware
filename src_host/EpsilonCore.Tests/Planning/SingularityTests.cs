using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Machines;
using EpsilonMotion;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Planning;

/// <summary>
/// Moves that start at a singularity of the kinematics keep to the actuators' limits. A SCARA arm stretched out is
/// one: as the nozzle moves in a short way, the elbow turns as the square root of the distance, so a move sampled only
/// at even steps of the path sees too little of the joints' curvature and starts with a jump in the joints' speed.
/// </summary>
public class SingularityTests
{
    /// <summary>
    /// Substeps per degree of the 200 step, 16 microstep motors of <see cref="TestMachines.Motor"/>.
    /// </summary>
    private const double SUBSTEPS_PER_DEGREE = 200.0 * 16 * CurveFitter.SUBSTEPS_PER_MICROSTEP / 360;

    /// <summary>
    /// The maximum acceleration of <see cref="TestMachines.Motor"/>, in substeps per second squared.
    /// </summary>
    private const double ACCELERATION_LIMIT = 3000 * SUBSTEPS_PER_DEGREE;

    /// <summary>
    /// The SCARA arm of <see cref="TestMachines.ScaraWithDrivers"/> stretched out along X (both links of
    /// <see cref="TestMachines.ArmLength"/>), pulling straight in: neither joint is sent more than half again its
    /// maximum acceleration (a margin for the smoothing window and the curve fit), and the elbow starts from rest
    /// within its maximum acceleration, without a jump in its speed. Sampled only every 0.1 mm, the elbow started at
    /// about 1.7 times its maximum acceleration (on Lil Bin, four times).
    /// </summary>
    [Fact]
    public void PullingInFromStretchedOutKeepsToTheAccelerationLimit()
    {
        double reach = 2 * TestMachines.ArmLength.Millimeters;
        MachineStatePredicted machine = TestMachines.ScaraWithDrivers(startX: reach, startY: 0);
        MoveCommand move = MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(reach / 2)).Add(1, Length.Zero),
            Speed.FromMillimetersPerSecond(20)).Value!;

        List<StepperSegment> elbow = StepperCurves.Segments(machine, [move], boardStepper: 1);
        List<StepperSegment> shoulder = StepperCurves.Segments(machine, [move], boardStepper: 0);

        Assert.All(elbow.Concat(shoulder), segment => Assert.True(segment.PeakAcceleration <= 1.5 * ACCELERATION_LIMIT,
            $"A segment at {segment.Start:0.000} s accelerates at {segment.PeakAcceleration / SUBSTEPS_PER_DEGREE:0} °/s²."));
        Assert.True(elbow[0].StartAcceleration <= 1.05 * ACCELERATION_LIMIT,
            $"The elbow starts at {elbow[0].StartAcceleration / SUBSTEPS_PER_DEGREE:0} °/s².");
    }
}
