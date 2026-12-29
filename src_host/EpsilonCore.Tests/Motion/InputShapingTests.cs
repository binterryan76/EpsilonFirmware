using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Shaping;
using EpsilonCore.Planning;
using EpsilonCore.Tests.Planning;
using System.Collections.Immutable;
using EpsilonMotion;
using UnitsNet;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Tests for input shaping: the <see cref="InputShaper"/> definitions, <see cref="SetInputShaperCommand"/> and how
/// <see cref="TrajectoryEncoder"/> shapes a stepper's curves.
/// </summary>
public class InputShapingTests
{
    /// <summary>
    /// The proximal stepper of <see cref="TestMachines.ScaraWithDrivers"/>: rotational actuator 0, board stepper 0.
    /// </summary>
    private static readonly ActuatorKey Proximal = new(false, 0);

    /// <summary>
    /// Every shaper's weights add up to 1, its last impulse is where Klipper puts it, and it leaves little of the
    /// vibration at its frequency (none for the zero vibration shapers); the more insensitive ones leave less than ZV
    /// when the frequency is 20 % off.
    /// </summary>
    /// <param name="type">The shaper type.</param>
    /// <param name="periods">Its duration in damped periods.</param>
    /// <param name="atFrequency">The most vibration it leaves at its frequency.</param>
    [Theory]
    [InlineData(InputShaperType.ZV, 0.5, 1e-9)]
    [InlineData(InputShaperType.MZV, 0.75, 0.1)]
    [InlineData(InputShaperType.ZVD, 1.0, 1e-9)]
    [InlineData(InputShaperType.EI, 1.0, 0.06)]
    [InlineData(InputShaperType.TwoHumpEI, 1.5, 0.06)]
    [InlineData(InputShaperType.ThreeHumpEI, 2.0, 0.06)]
    public void ShapersCancelTheirFrequency(InputShaperType type, double periods, double atFrequency)
    {
        InputShaper shaper = new(type, Frequency.FromHertz(40));
        (double[] weights, double[] times) = shaper.Impulses();

        Assert.Equal(1.0, weights.Sum(), 9);
        double dampedPeriod = 1 / (40 * Math.Sqrt(1 - (0.1 * 0.1)));
        Assert.Equal(periods * dampedPeriod, shaper.Duration.Seconds, 9);
        Assert.InRange(Vibration(shaper, 40), 0, atFrequency);
        if (type != InputShaperType.ZV)
            Assert.True(Vibration(shaper, 48) < Vibration(new InputShaper(InputShaperType.ZV, Frequency.FromHertz(40)), 48));
    }

    /// <summary>
    /// A shaped stepper follows the plan as late as an unshaped one: during the cruise it is where the unshaped one is,
    /// once the motion's later start (the shaper's centroid) is allowed for, and it ends in the same place; while it
    /// speeds up it differs, because the shaper spreads the change in speed out.
    /// </summary>
    [Fact]
    public void AShapedStepperLinesUp()
    {
        ICommand[] moves = [Move(20)];
        List<(double Time, double Position)> plain = StepperCurves.Curve(TestMachines.ScaraWithDrivers(), moves, 0);
        List<(double Time, double Position)> shaped = StepperCurves.Curve(Shaped(new InputShaper(InputShaperType.ZV, Frequency.FromHertz(50), 0)), moves, 0);

        // ZV at 50 Hz without damping: two halves 10 ms apart, so its centroid (and the lookahead) is 5 ms.
        double lookahead = 0.005;
        double start = plain[0].Time;
        double end = plain[^1].Time;
        foreach (double fraction in (double[])[0.4, 0.5, 0.6])
        {
            double time = start + ((end - start) * fraction);
            Assert.Equal(StepperCurves.At(plain, time), StepperCurves.At(shaped, time + lookahead), 1.0 * CurveFitter.SUBSTEPS_PER_MICROSTEP);
        }
        Assert.Equal(plain[^1].Position, shaped[^1].Position);

        // Measured on the exact curves: the segment ends that At interpolates between fall in different places on the
        // two curves, which alone can look like a microstep's difference. This move speeds the stepper up gently, so
        // the shaper moves it by about a sixth of a microstep.
        List<StepperSegment> plainSegments = StepperCurves.Segments(TestMachines.ScaraWithDrivers(), moves, 0);
        List<StepperSegment> shapedSegments = StepperCurves.Segments(Shaped(new InputShaper(InputShaperType.ZV, Frequency.FromHertz(50), 0)), moves, 0);
        double largest = Enumerable.Range(0, 400)
            .Select(i => plainSegments[0].Start + (i * 0.0005))
            .Max(time => Math.Abs(StepperCurves.ExactAt(plainSegments, time) - StepperCurves.ExactAt(shapedSegments, time + lookahead)));
        Assert.True(largest > CurveFitter.SUBSTEPS_PER_MICROSTEP / 16.0, $"The shaped stepper differs by at most {largest} substeps");
    }

    /// <summary>
    /// The command sets and removes a shaper, needs rest, refuses bad shapers and missing actuators, is unnecessary when
    /// nothing changes, and warns when the stop tail is shorter than the shaper's period.
    /// </summary>
    [Fact]
    public void TheCommandSetsTheShaper()
    {
        MachineStatePredicted machine = TestMachines.ScaraWithDrivers();
        InputShaper shaper = new(InputShaperType.MZV, Frequency.FromHertz(400));

        QueuedCommand set = new SetInputShaperCommand(Proximal, shaper).EnqueueCommandSpecific(machine);

        Assert.Equal(ErrorLevel.Success, set.ErrorLevel);
        Assert.Equal(shaper, set.ResultantMachine!.MotionSystem.InputShapers[Proximal]);
        Assert.True(new SetInputShaperCommand(Proximal, shaper).RequiresZeroVelocity);
        Assert.Equal(ErrorLevel.Unnecessary, new SetInputShaperCommand(Proximal, shaper).EnqueueCommandSpecific(set.ResultantMachine).ErrorLevel);
        QueuedCommand removed = new SetInputShaperCommand(Proximal, null).EnqueueCommandSpecific(set.ResultantMachine);
        Assert.Equal(ErrorLevel.Success, removed.ErrorLevel);
        Assert.Empty(removed.ResultantMachine!.MotionSystem.InputShapers);
        Assert.Equal(ErrorLevel.Unnecessary, new SetInputShaperCommand(Proximal, null).EnqueueCommandSpecific(machine).ErrorLevel);

        Assert.Equal(ErrorLevel.Warning, new SetInputShaperCommand(Proximal, shaper with { Frequency = Frequency.FromHertz(1) })
            .EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new SetInputShaperCommand(Proximal, shaper with { Frequency = Frequency.Zero })
            .EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new SetInputShaperCommand(Proximal, shaper with { Frequency = Frequency.FromHertz(600) })
            .EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new SetInputShaperCommand(Proximal, shaper with { DampingRatio = 1 })
            .EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new SetInputShaperCommand(new ActuatorKey(false, 7), shaper)
            .EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new SetInputShaperCommand(new ActuatorKey(true, 0), shaper)
            .EnqueueCommandSpecific(machine).ErrorLevel);
    }

    /// <summary>
    /// The vibration a shaper leaves of an oscillator's, as a fraction of what one impulse leaves.
    /// </summary>
    /// <param name="shaper">The shaper.</param>
    /// <param name="hertz">The oscillator's undamped frequency, with the shaper's damping ratio.</param>
    /// <returns>The fraction.</returns>
    private static double Vibration(InputShaper shaper, double hertz)
    {
        (double[] weights, double[] times) = shaper.Impulses();
        double omega = 2 * Math.PI * hertz;
        double damping = shaper.DampingRatio;
        double dampedOmega = omega * Math.Sqrt(1 - (damping * damping));
        double cosines = 0;
        double sines = 0;
        for (int i = 0; i < weights.Length; i++)
        {
            double decay = Math.Exp(damping * omega * times[i]);
            cosines += weights[i] * decay * Math.Cos(dampedOmega * times[i]);
            sines += weights[i] * decay * Math.Sin(dampedOmega * times[i]);
        }
        return Math.Exp(-damping * omega * times[^1]) * Math.Sqrt((cosines * cosines) + (sines * sines));
    }

    /// <summary>
    /// <see cref="TestMachines.ScaraWithDrivers"/> with a shaper on its proximal stepper.
    /// </summary>
    /// <param name="shaper">The shaper.</param>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted Shaped(InputShaper shaper) =>
        new SetInputShaperCommand(Proximal, shaper).EnqueueCommandSpecific(TestMachines.ScaraWithDrivers()).ResultantMachine!;

    /// <summary>
    /// A move of the SCARA's X axis.
    /// </summary>
    /// <param name="x">X target in mm.</param>
    /// <returns>The command.</returns>
    private static MoveCommand Move(double x) =>
        MoveCommand.New(ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(x)), Speed.FromMillimetersPerSecond(20)).Value!;
}
