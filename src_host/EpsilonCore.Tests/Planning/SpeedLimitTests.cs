using EpsilonCore.Actuator;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Machines;
using EpsilonCore.Planning;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Planning;

/// <summary>
/// Tests for the actuators' two tiers of limits (<see cref="IActuatorRotational.QualitySpeed"/> and
/// <see cref="IActuatorRotational.QualityAcceleration"/> and <see cref="IActuatorRotational.QualitySquareCornerSpeed"/>
/// under <see cref="IActuatorRotational.MaxSpeed"/>, <see cref="IActuatorRotational.MaxAcceleration"/> and
/// <see cref="IActuatorRotational.MaxSquareCornerSpeed"/>) and how the speed factor S scales them: speeds and corner
/// speeds by S and accelerations by S², up to the absolute limits.
/// </summary>
public class SpeedLimitTests
{
    /// <summary>
    /// A requested speed far above what the actuators allow, like <c>G0</c>'s, so only the actuators limit the move.
    /// </summary>
    private const double RAPID_MM_PER_SECOND = 100_000;

    /// <summary>
    /// With quality limits at half the absolute speed and a quarter of the absolute acceleration, a rapid is a pure
    /// time scale of the speed factor until S reaches 2, where both tiers meet, and isn't sped up beyond it.
    /// </summary>
    [Fact]
    public void SpeedFactorScalesTheQualityLimitsUpToTheAbsoluteOnes()
    {
        MachineStatePredicted machine = Machine(qualitySpeedFraction: 0.5, qualityAccelerationFraction: 0.25);
        double atOne = Estimate(machine, 1.0);

        Assert.Equal(2 * atOne, Estimate(machine, 0.5), atOne * 1e-3);
        Assert.Equal(atOne / 2, Estimate(machine, 2.0), atOne * 1e-3);
        Assert.Equal(atOne / 2, Estimate(machine, 4.0), atOne * 1e-3);
    }

    /// <summary>
    /// With the quality limits at their default (the absolute ones), a speed factor below 1 still slows a rapid (the
    /// actuators' limits are scaled too, not only the requested speed), but one above 1 can't speed it up.
    /// </summary>
    [Fact]
    public void RapidsSlowDownWithTheSpeedFactor()
    {
        MachineStatePredicted machine = TestMachines.Scara();
        double atOne = Estimate(machine, 1.0);

        Assert.Equal(2 * atOne, Estimate(machine, 0.5), atOne * 1e-3);
        Assert.Equal(atOne, Estimate(machine, 1.5), atOne * 1e-3);
    }

    /// <summary>
    /// Through a corner the speed factor is a pure time scale too, because the quality square corner speeds are scaled
    /// by S like the quality speeds: with all three quality limits at their fractions, until S reaches 2, where every
    /// tier meets its absolute limit, and no faster beyond it.
    /// </summary>
    [Fact]
    public void CornersScaleWithTheSpeedFactorUpToTheirMax()
    {
        MachineStatePredicted machine = Machine(qualitySpeedFraction: 0.5, qualityAccelerationFraction: 0.25);
        (double X, double Y)[] path = [(30, 30), (10, 40)];
        double atOne = Estimate(machine, 1.0, path);

        Assert.Equal(2 * atOne, Estimate(machine, 0.5, path), atOne * 1e-3);
        Assert.Equal(atOne / 2, Estimate(machine, 2.0, path), atOne * 1e-3);
        Assert.Equal(atOne / 2, Estimate(machine, 4.0, path), atOne * 1e-3);
    }

    /// <summary>
    /// With the quality square corner speeds at their default (the max ones), a speed factor above 1 doesn't take a
    /// corner any faster, so a cornering path speeds up less than its straight parts alone would.
    /// </summary>
    [Fact]
    public void CornersDontPassTheirMaxSpeed()
    {
        MachineStatePredicted slowCorners = Machine(qualitySpeedFraction: 0.5, qualityAccelerationFraction: 0.25,
            qualityCornerFraction: 1.0);
        (double X, double Y)[] path = [(30, 30), (10, 40)];
        double atOne = Estimate(slowCorners, 1.0, path);

        Assert.True(Estimate(slowCorners, 2.0, path) > atOne / 2 + atOne * 1e-3);
    }

    /// <summary>
    /// A quality limit must be above 0 and at most its absolute limit.
    /// </summary>
    [Fact]
    public void QualityLimitsAreValidated()
    {
        MachineStatePredicted machine = TestMachines.Scara();
        StepperMotor motor = TestMachines.Motor("Spare");

        Assert.Equal(ErrorLevel.Error, Add(machine, motor with { QualitySpeed = motor.MaxSpeed * 1.5 }));
        Assert.Equal(ErrorLevel.Error, Add(machine, motor with { QualitySpeed = RotationalSpeed.Zero }));
        Assert.Equal(ErrorLevel.Error, Add(machine, motor with { QualityAcceleration = motor.MaxAcceleration * 2 }));
        Assert.Equal(ErrorLevel.Error, Add(machine, motor with { QualityAcceleration = RotationalAcceleration.Zero }));
        Assert.Equal(ErrorLevel.Error, Add(machine, motor with { QualitySquareCornerSpeed = motor.MaxSquareCornerSpeed * 1.5 }));
        Assert.Equal(ErrorLevel.Error, Add(machine, motor with { QualitySquareCornerSpeed = RotationalSpeed.Zero }));
        Assert.Equal(ErrorLevel.Success, Add(machine, motor with { QualitySpeed = motor.MaxSpeed / 2 }));
    }

    /// <summary>
    /// Plans adding a rotational actuator.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="motor">The actuator.</param>
    /// <returns>How the command was judged.</returns>
    private static ErrorLevel Add(MachineStatePredicted machine, StepperMotor motor) =>
        new AddActuatorRotationalCommand(motor).EnqueueCommandSpecific(machine).ErrorLevel;

    /// <summary>
    /// The homed test SCARA machine (<see cref="TestMachines.ScaraSetupCommands"/>) at (40, 10), with its motors'
    /// quality limits set to fractions of their absolute ones.
    /// </summary>
    /// <param name="qualitySpeedFraction">Each motor's quality speed over its max speed.</param>
    /// <param name="qualityAccelerationFraction">Each motor's quality acceleration over its max acceleration.</param>
    /// <param name="qualityCornerFraction">Each motor's quality square corner speed over its max one; null for
    /// <paramref name="qualitySpeedFraction"/>, so a speed factor is a pure time scale until every tier meets its
    /// absolute limit.</param>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted Machine(double qualitySpeedFraction, double qualityAccelerationFraction,
        double? qualityCornerFraction = null) =>
        TestMachines.Build(TestMachines.ScaraSetupCommands(Length.FromMillimeters(40), Length.FromMillimeters(10))
            .Select(command => command is AddActuatorRotationalCommand { Actuator: StepperMotor motor } add
                ? add with
                {
                    Actuator = motor with
                    {
                        QualitySpeed = motor.MaxSpeed * qualitySpeedFraction,
                        QualityAcceleration = motor.MaxAcceleration * qualityAccelerationFraction,
                        QualitySquareCornerSpeed = motor.MaxSquareCornerSpeed * (qualityCornerFraction ?? qualitySpeedFraction),
                    },
                }
                : command));

    /// <summary>
    /// Solves rapids from (40, 10) through each point of a path at a speed factor and returns how long they take.
    /// </summary>
    /// <param name="machine">The machine, at (40, 10).</param>
    /// <param name="speedFactor">The speed factor S.</param>
    /// <param name="path">The points to move to, in mm; (10, 40) if none are given.</param>
    /// <returns>The moves' solved durations in seconds, without the machine's smoothing window, which the last move
    /// before rest also counts (see <see cref="MotionPlanner"/>).</returns>
    private static double Estimate(MachineStatePredicted machine, double speedFactor, params (double X, double Y)[] path)
    {
        MotionPlanner planner = new(machine) { EncodeMoves = false, SpeedFactor = speedFactor };
        List<QueuedCommand> released = [];
        foreach ((double x, double y) in path.Length > 0 ? path : [(10, 40)])
        {
            MoveCommand rapid = MoveCommand.New(
                ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(x)).Add(1, Length.FromMillimeters(y)),
                Speed.FromMillimetersPerSecond(RAPID_MM_PER_SECOND)).Value!;
            PlanStep step = planner.Plan(rapid);
            Assert.Equal(PlanStepKind.Planned, step.Kind);
            released.AddRange(step.ReadyToSend);
        }
        released.AddRange(planner.Flush());

        Assert.Equal(path.Length > 0 ? path.Length : 1, released.Count);
        Duration total = released.Aggregate(Duration.Zero, (sum, queued) => sum + queued.ExpectedDuration);
        return (total - machine.MotionSystem.SmoothTime).Seconds;
    }
}
