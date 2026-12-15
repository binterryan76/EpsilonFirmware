using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.SetupCommands;
using EpsilonCore.Communication;
using EpsilonCore.Extrusion;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Planning;
using EpsilonCore.Tests.Fakes;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Extrusion;

/// <summary>
/// Tests for pressure advance: <see cref="SetPressureAdvanceCommand"/> and how <see cref="TrajectoryEncoder"/> applies
/// an <see cref="Extruder"/>'s K and smooth time to its stepper's curves.
/// </summary>
public class PressureAdvanceTests
{
    /// <summary>
    /// The extruder's filament axis id in <see cref="Machine"/>: after the SCARA's X and Y.
    /// </summary>
    private const uint E_AXIS = 2;

    /// <summary>
    /// The extruder's board stepper in <see cref="Machine"/>: after the SCARA's two.
    /// </summary>
    private const byte E_STEPPER = 2;

    /// <summary>
    /// The extruder stepper's substeps per mm: 200 × 16 microsteps per 8 mm, 256 substeps each.
    /// </summary>
    private const double E_SUBSTEPS_PER_MM = 400.0 * CurveFitter.SUBSTEPS_PER_MICROSTEP;

    /// <summary>
    /// While the toolhead moves and extrudes, the extruder runs K times its speed ahead of where it runs without
    /// pressure advance, and it ends in the same place.
    /// </summary>
    [Fact]
    public void ExtrudingMovesAreAdvanced()
    {
        // 20 mm at 20 mm/s pushing 2 mm: 2 mm/s of filament, so K = 0.05 s is 0.1 mm ahead.
        ICommand[] moves = [Move(x: 20, e: 2)];
        List<(double Time, double Position)> plain = ExtruderCurve(Machine(), moves);
        List<(double Time, double Position)> advanced = ExtruderCurve(Machine(Duration.FromMilliseconds(50)), moves);

        double middle = (plain[0].Time + plain[^1].Time) / 2;
        Assert.InRange(At(advanced, middle) - At(plain, middle), 0.09 * E_SUBSTEPS_PER_MM, 0.11 * E_SUBSTEPS_PER_MM);
        Assert.Equal(plain[^1].Position, advanced[^1].Position);
        Assert.Equal(2 * E_SUBSTEPS_PER_MM, advanced[^1].Position, 1.0 * CurveFitter.SUBSTEPS_PER_MICROSTEP);
    }

    /// <summary>
    /// Retracting (filament only, backwards) isn't advanced.
    /// </summary>
    [Fact]
    public void RetractsAreNotAdvanced()
    {
        ICommand[] moves = [Move(e: -1, speedMmPerSecond: 20)];
        List<(double Time, double Position)> plain = ExtruderCurve(Machine(), moves);
        List<(double Time, double Position)> advanced = ExtruderCurve(Machine(Duration.FromMilliseconds(50)), moves);

        Assert.Equal(plain, advanced);
    }

    /// <summary>
    /// A longer smooth time doesn't make the extruder late: during the cruise it is where it is with the machine's
    /// window, once the whole motion's later start (the lookahead, half the difference) is allowed for.
    /// </summary>
    [Fact]
    public void ALongerWindowStillLinesUp()
    {
        ICommand[] moves = [Move(x: 20, e: 2)];
        List<(double Time, double Position)> machineWindow = ExtruderCurve(Machine(smoothTime: Duration.FromMilliseconds(20)), moves);
        List<(double Time, double Position)> longWindow = ExtruderCurve(Machine(smoothTime: Duration.FromMilliseconds(60)), moves);

        double lookahead = 0.02;
        double start = machineWindow[0].Time;
        double end = machineWindow[^1].Time;
        foreach (double fraction in (double[])[0.3, 0.5, 0.7])
        {
            double time = start + ((end - start) * fraction);
            Assert.Equal(At(machineWindow, time), At(longWindow, time + lookahead), 1.0 * CurveFitter.SUBSTEPS_PER_MICROSTEP);
        }
        Assert.Equal(machineWindow[^1].Position, longWindow[^1].Position);
    }

    /// <summary>
    /// The command changes K (and the smooth time), refuses bad values, needs rest only for a new smooth time, and
    /// is unnecessary when nothing changes.
    /// </summary>
    [Fact]
    public void TheCommandSetsTheExtruder()
    {
        MachineStatePredicted machine = Machine();

        QueuedCommand set = new SetPressureAdvanceCommand(0, Duration.FromMilliseconds(40), Duration.FromMilliseconds(30))
            .EnqueueCommandSpecific(machine);

        Assert.Equal(ErrorLevel.Success, set.ErrorLevel);
        Extruder extruder = set.ResultantMachine!.Entities.Extruders[0];
        Assert.Equal(0.04, extruder.PressureAdvance.Seconds, 9);
        Assert.Equal(0.03, extruder.PressureAdvanceSmoothTime.Seconds, 9);
        Assert.False(new SetPressureAdvanceCommand(0, Duration.Zero).RequiresZeroVelocity);
        Assert.True(new SetPressureAdvanceCommand(0, Duration.Zero, Duration.FromMilliseconds(30)).RequiresZeroVelocity);
        Assert.Equal(ErrorLevel.Unnecessary, new SetPressureAdvanceCommand(0, Duration.Zero).EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new SetPressureAdvanceCommand(0, Duration.FromMilliseconds(-1)).EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new SetPressureAdvanceCommand(0, Duration.Zero, Duration.Zero).EnqueueCommandSpecific(machine).ErrorLevel);
        Assert.Equal(ErrorLevel.Error, new SetPressureAdvanceCommand(7, Duration.Zero).EnqueueCommandSpecific(machine).ErrorLevel);
    }

    /// <summary>
    /// The SCARA arm with drivers of <see cref="TestMachines.ScaraWithDriversSetupCommands"/> at (40, 10) and an
    /// extruder (filament axis <see cref="E_AXIS"/>, driven by board stepper <see cref="E_STEPPER"/> on pins 16 and 17).
    /// </summary>
    /// <param name="pressureAdvance">The extruder's K.</param>
    /// <param name="smoothTime">The extruder's smooth time, or null for the default.</param>
    /// <returns>The machine.</returns>
    private static MachineStatePredicted Machine(Duration pressureAdvance = default, Duration? smoothTime = null)
    {
        Pin step = TestMachines.OutputPin(16);
        Pin direction = TestMachines.OutputPin(17);
        return TestMachines.Build(
        [
            .. TestMachines.ScaraWithDriversSetupCommands(Length.FromMillimeters(40), Length.FromMillimeters(10)),
            new AddPinCommand(step),
            new AddPinCommand(direction),
            new AddLinearAxisCommand(new AxisLinear("E", KinematicSystemId: 0,
                PosMin: Length.FromMillimeters(-1000), PosMax: Length.FromMillimeters(1000))),
            new AddActuatorLinearCommand(new StepperMotorLinear(0, "Extruder Motor", 0, 200, 16,
                Speed.FromMillimetersPerSecond(100), Speed.FromMillimetersPerSecond(50), Speed.FromMillimetersPerSecond(10),
                Acceleration.FromMillimetersPerSecondSquared(5000), Length.FromMillimeters(8), new StepperDriver(step, direction))),
            new AddExtruderCommand(new Extruder("E", E_AXIS, 0)
            {
                PressureAdvance = pressureAdvance,
                PressureAdvanceSmoothTime = smoothTime ?? Extruder.DefaultPressureAdvanceSmoothTime,
            }),
        ]);
    }

    /// <summary>
    /// A move of the machine's axes.
    /// </summary>
    /// <param name="x">X target in mm, or null to leave X.</param>
    /// <param name="e">Filament target in mm, or null to leave it.</param>
    /// <param name="speedMmPerSecond">The requested speed.</param>
    /// <returns>The command.</returns>
    private static MoveCommand Move(double? x = null, double? e = null, double speedMmPerSecond = 20)
    {
        ImmutableDictionary<uint, Length> positions = ImmutableDictionary<uint, Length>.Empty;
        if (x is double xMm)
            positions = positions.Add(0, Length.FromMillimeters(xMm));
        if (e is double eMm)
            positions = positions.Add(E_AXIS, Length.FromMillimeters(eMm));
        return MoveCommand.New(positions, Speed.FromMillimetersPerSecond(speedMmPerSecond)).Value!;
    }

    /// <summary>
    /// Plans commands from a machine and reads the extruder stepper's curve from the slices sent: its position (in
    /// substeps from where it started) at the end of each of its segments.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="commands">The commands.</param>
    /// <returns>The points of the curve, in time order (seconds on the encoder's clock).</returns>
    private static List<(double Time, double Position)> ExtruderCurve(MachineStatePredicted machine, IEnumerable<ICommand> commands)
    {
        MotionPlanner planner = new(machine);
        List<QueuedCommand> released = [];
        foreach (ICommand command in commands)
        {
            PlanStep step = planner.Plan(command);
            Assert.True(step.Kind == PlanStepKind.Planned, step.Error);
            released.AddRange(step.ReadyToSend);
        }
        released.AddRange(planner.Flush());

        List<(double, double)> curve = [];
        double position = 0;
        foreach (QueuedCommand command in released)
        {
            if (command.Command is not TrajectorySlice slice)
                continue;
            foreach (BoardMessage message in command.Messages)
            {
                DecodedMessage move = CommunicationSchema.Decode(message.Bytes.AsSpan()).Value!;
                ulong duration = move["duration"].Bits;
                ulong steppers = move["steppers"].Bits;
                IReadOnlyList<ImmutableArray<RawValue>> segments = move.Entries("segments");
                int next = 0;
                for (int stepper = 0; stepper < 8; stepper++)
                {
                    if ((steppers & (1ul << stepper)) == 0)
                        continue;
                    ulong elapsed = 0;
                    while (elapsed < duration && next < segments.Count)
                    {
                        elapsed += segments[next][0].Bits;
                        if (stepper == E_STEPPER)
                        {
                            position += (long)segments[next][1].Bits;
                            curve.Add((slice.Start + ((double)elapsed / FakeBoard.CLOCK_HZ), position));
                        }
                        next++;
                    }
                }
            }
        }

        Assert.NotEmpty(curve);
        return curve;
    }

    /// <summary>
    /// A curve's position at a time, linear between its points and constant outside them.
    /// </summary>
    /// <param name="curve">The curve's points, in time order.</param>
    /// <param name="time">The time.</param>
    /// <returns>The position.</returns>
    private static double At(List<(double Time, double Position)> curve, double time)
    {
        if (time <= curve[0].Time)
            return curve[0].Position;
        for (int i = 1; i < curve.Count; i++)
            if (time <= curve[i].Time)
            {
                (double t0, double p0) = curve[i - 1];
                (double t1, double p1) = curve[i];
                return p0 + ((p1 - p0) * (time - t0) / (t1 - t0));
            }
        return curve[^1].Position;
    }
}
