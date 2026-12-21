using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Communication;
using EpsilonCore.Planning;
using EpsilonCore.Tests.Fakes;
using EpsilonMotion;
using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Cross tests of the firmware's step generation (<c>src_mcu/core/src/motion.cpp</c>) against the host's curves: MOVEs
/// built by <see cref="EpsilonMotion.TrajectoryEncoder"/> (or by hand) go straight into a simulated board's buffer, its clock is advanced
/// by hand, and every step it makes must be where the host's curve crosses halfway between two microsteps.
/// </summary>
public sealed class StepGenerationTests : IDisposable
{
    /// <summary>
    /// The simulated board's clock rate, as <see cref="TestMachines.Identity"/> reports.
    /// </summary>
    private const double TICKS_PER_SECOND = FakeBoard.CLOCK_HZ;

    /// <summary>
    /// How far a step may be from where the host's curve crosses: the board solves to a quarter tick and rounds to a
    /// tick.
    /// </summary>
    private const double TICK_TOLERANCE = 1;

    /// <summary>
    /// How far the clock moves per poll: 0.1 ms.
    /// </summary>
    private const ulong POLL_TICKS = (ulong)(TICKS_PER_SECOND / 10_000);

    /// <summary>
    /// The steppers' instant-stop speed, in microsteps per second: slower stops are instant.
    /// </summary>
    private const long INSTANT_STOP_SPEED = 100;

    /// <summary>
    /// The steppers' babystep speed, in microsteps per second.
    /// </summary>
    private const long BABYSTEP_SPEED = 2000;

    /// <summary>
    /// The steppers' babystep acceleration, in microsteps per second squared.
    /// </summary>
    private const long BABYSTEP_ACCELERATION = 200_000;

    /// <summary>
    /// The stop tail the tests that use one set up.
    /// </summary>
    private static readonly Duration StopTail = Duration.FromSeconds(0.1);

    /// <summary>
    /// Step pins of the board's steppers 0 and 1 (each direction pin is the next pin).
    /// </summary>
    private static readonly byte[] StepPins = [10, 12];

    private readonly int handle;

    /// <summary>
    /// The board's tick when each step was taken from it by <see cref="Run"/>, by step.
    /// </summary>
    private readonly Dictionary<NativeStep, ulong> lastTakenAt = [];

    /// <summary>
    /// Creates and starts a simulated board with steppers 0 and 1 set up.
    /// </summary>
    public StepGenerationTests()
    {
        lock (NativeBoard.BoardLock)
        {
            handle = NativeBoard.Create((uint)TICKS_PER_SECOND);
            Assert.True(handle >= 0);
            NativeBoard.Start(handle, 1);
        }
        for (byte stepper = 0; stepper < StepPins.Length; stepper++)
            Assert.True(Inject(Encode(nameof(CommandCode.CONFIG_STEPPER), stepper, StepPins[stepper], (byte)(StepPins[stepper] + 1),
                (byte)255, false, false, (ulong)INSTANT_STOP_SPEED * 256, (ulong)BABYSTEP_SPEED * 256, (ulong)BABYSTEP_ACCELERATION * 256)));
    }

    /// <summary>
    /// Frees the simulated board.
    /// </summary>
    public void Dispose()
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.Destroy(handle);
    }

    /// <summary>
    /// The SCARA arm's moves, as the planner sends them, step exactly where their curves cross each half microstep. With
    /// a step lead (a port that times steps itself, such as the RP2040's PIO) every step is handed over before it is
    /// due, the moves' joins included, and still lands at the same tick.
    /// </summary>
    /// <param name="stepLeadMicroseconds">The port's step lead.</param>
    [Theory]
    [InlineData(0u)]
    [InlineData(3000u)]
    public void PlannedMovesStepWhereTheCurvesCross(uint stepLeadMicroseconds)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.SetStepLead(handle, stepLeadMicroseconds);
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        List<QueuedCommand> released = [];
        foreach (ICommand move in new[] { Move(30, 20), Move(-10, 45), Move(25, -30) })
            released.AddRange(planner.Plan(move).ReadyToSend);
        released.AddRange(planner.Flush());

        IReadOnlyList<NativeStep> steps =
            RunAndCompare([.. released.SelectMany(command => command.Messages).Select(message => message.Bytes.ToArray())]);

        if (stepLeadMicroseconds > 0)
            Assert.All(steps, step => Assert.True(step.Tick > lastTakenAt[step],
                $"A step due at tick {step.Tick} was handed over at {lastTakenAt[step]}, too late."));
    }

    /// <summary>
    /// A curve that turns back inside a segment steps forward, then back, and ends on its microstep.
    /// </summary>
    [Fact]
    public void CurvesThatTurnBackStepBothWays()
    {
        ulong half = (ulong)(TICKS_PER_SECOND * 0.05);
        byte[] move = Encode(nameof(CommandCode.MOVE), half * 2, (byte)1, SchemaValue.Group(
        [
            [half, 10L * 256, -2_000_000L],
            [half, -10L * 256, 0L],
        ]));

        IReadOnlyList<NativeStep> steps = RunAndCompare([move]);

        Assert.Contains(steps, step => step.DirHigh != 0);
        Assert.Contains(steps, step => step.DirHigh == 0);
    }

    /// <summary>
    /// With k = ½ a curve takes twice as long: every step is where the host's curve crosses, on a clock running at half
    /// speed.
    /// </summary>
    [Fact]
    public void TimeScaleSlowsCurves()
    {
        ulong ticks = (ulong)(TICKS_PER_SECOND * 0.2);
        byte[] move = Encode(nameof(CommandCode.MOVE), ticks, (byte)1, SchemaValue.Group([[ticks, 60L * 256, 0L]]));
        Dictionary<int, List<(double Tick, bool Forward)>> expected = ExpectedSteps([move], out ulong totalTicks);
        Assert.True(Inject(Encode(nameof(CommandCode.SET_TIME_SCALE), 0.5f, 0f)));

        IReadOnlyList<NativeStep> steps = Run([move], totalTicks * 2);

        // The virtual clock leaves the real one at a poll, so the offset is measured from the first step.
        List<(double Tick, bool Forward)> wanted = expected[0];
        Assert.Equal(wanted.Count, steps.Count);
        double offset = steps[0].Tick - (2 * wanted[0].Tick);
        for (int i = 0; i < steps.Count; i++)
            Assert.True(Math.Abs(steps[i].Tick - ((2 * wanted[i].Tick) + offset)) <= 2 * TICK_TOLERANCE,
                $"Step {i}: at tick {steps[i].Tick}, expected {(2 * wanted[i].Tick) + offset:F1}");
    }

    /// <summary>
    /// A board that stops in the middle of a fast move runs the stop tail: its stepper carries on the same way,
    /// slowing linearly to rest over the stop tail, and ends at rest on the microstep it reached. With a step lead the
    /// steps already handed over are made, and the tail starts where they end.
    /// </summary>
    /// <param name="stepLeadMicroseconds">The port's step lead.</param>
    [Theory]
    [InlineData(0u)]
    [InlineData(3000u)]
    public void FastStopsRunTheStopTail(uint stepLeadMicroseconds)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.SetStepLead(handle, stepLeadMicroseconds);
        Assert.True(Inject(Encode(nameof(CommandCode.CONFIG_STOP_TAIL), StopTail)));
        ulong ticks = (ulong)TICKS_PER_SECOND;
        Assert.True(Inject(Encode(nameof(CommandCode.MOVE), ticks, (byte)1, SchemaValue.Group([[ticks, 400L * 256, 0L]]))));

        // Halfway through the S-curve the stepper is at its fastest: 1.5 × 400 = 600 microsteps per second.
        List<NativeStep> steps = Poll(8000, poll =>
        {
            if (poll == 5000)
                NativeBoard.ReportStop(handle, (byte)BoardRunState.Paused);
        });

        ulong stoppedAt = (5000 * POLL_TICKS) + (ulong)(stepLeadMicroseconds * TICKS_PER_SECOND / 1_000_000);
        List<NativeStep> tail = [.. steps.Where(step => step.Tick > stoppedAt)];
        Assert.InRange(tail.Count, 26, 34);
        Assert.All(tail, step => Assert.True(step.DirHigh != 0 && step.Tick <= stoppedAt + (ulong)(StopTail.Seconds * TICKS_PER_SECOND)));
        for (int i = 2; i < tail.Count; i++)
            Assert.True(tail[i].Tick - tail[i - 1].Tick >= tail[i - 1].Tick - tail[i - 2].Tick - 2, $"Step {i} of the tail sped up");
        AssertAtRest(steps);
        Assert.Equal((byte)BoardRunState.Paused, RunState());
    }

    /// <summary>
    /// A stop below every stepper's instant-stop speed is instant, even with a stop tail set up.
    /// </summary>
    [Fact]
    public void SlowStopsAreInstant()
    {
        Assert.True(Inject(Encode(nameof(CommandCode.CONFIG_STOP_TAIL), StopTail)));
        ulong ticks = (ulong)TICKS_PER_SECOND;
        Assert.True(Inject(Encode(nameof(CommandCode.MOVE), ticks, (byte)1, SchemaValue.Group([[ticks, 40L * 256, 0L]]))));

        List<NativeStep> steps = Poll(8000, poll =>
        {
            if (poll == 5000)
                NativeBoard.ReportStop(handle, (byte)BoardRunState.Paused);
        });

        Assert.All(steps, step => Assert.True(step.Tick <= 5000 * POLL_TICKS));
        AssertAtRest(steps);
    }

    /// <summary>
    /// A MOVE that ends moving with no MOVE after it runs dry: the board reports <c>RAN_DRY</c>, runs the stop tail and
    /// pauses, keeping its position and its driver enabled, with or without a step lead.
    /// </summary>
    /// <param name="stepLeadMicroseconds">The port's step lead.</param>
    [Theory]
    [InlineData(0u)]
    [InlineData(3000u)]
    public void RunningDryRunsTheStopTailAndPauses(uint stepLeadMicroseconds)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.SetStepLead(handle, stepLeadMicroseconds);
        Assert.True(Inject(Encode(nameof(CommandCode.CONFIG_STOP_TAIL), StopTail)));
        ulong ticks = (ulong)(TICKS_PER_SECOND * 0.5);
        Assert.True(Inject(Encode(nameof(CommandCode.MOVE), ticks, (byte)1, SchemaValue.Group([[ticks, 100L * 256, 400L * 256]]))));

        List<NativeStep> steps = Poll(8000);

        // 400 microsteps per second, slowing to rest over 0.1 s, goes about 20 microsteps further.
        Assert.InRange(steps.Count, 100 + 17, 100 + 23);
        Assert.All(steps, step => Assert.True(step.DirHigh != 0));
        AssertAtRest(steps);
        Assert.Equal((byte)BoardRunState.Paused, RunState());
        lock (NativeBoard.BoardLock)
        {
            NativeBoard.StepperPosition(handle, 0, out byte enabled, out _, out _);
            Assert.Equal(1, enabled);
        }
    }

    /// <summary>
    /// A babystep at rest makes its microsteps one way, speeding up and slowing down within the babystep speed, and
    /// counts them apart from the curves.
    /// </summary>
    [Fact]
    public void BabystepsRampAtRest()
    {
        // The steppers are set up by the first poll.
        Poll(1);
        InjectImmediate(Encode(nameof(CommandCode.BABYSTEP), (byte)0, 20L));

        List<NativeStep> steps = Poll(2000);

        Assert.Equal(20, steps.Count);
        Assert.All(steps, step => Assert.True(step.DirHigh != 0 && step.StepPin == StepPins[0]));
        double shortest = steps.Zip(steps.Skip(1), (a, b) => (double)(b.Tick - a.Tick)).Min();
        Assert.True(shortest >= (TICKS_PER_SECOND / BABYSTEP_SPEED) - 2, $"Babysteps {shortest} ticks apart");
        Assert.True(steps[1].Tick - steps[0].Tick > steps[10].Tick - steps[9].Tick, "Babysteps don't speed up");
        Assert.Equal((0L, 20L), Counts(0));
    }

    /// <summary>
    /// Babysteps during a move add to it: the curve's microsteps and the babysteps are counted apart, and the steps
    /// made add up to both.
    /// </summary>
    [Fact]
    public void BabystepsAddToMoves()
    {
        ulong ticks = (ulong)(TICKS_PER_SECOND * 0.5);
        Assert.True(Inject(Encode(nameof(CommandCode.MOVE), ticks, (byte)1, SchemaValue.Group([[ticks, 200L * 256, 0L]]))));

        List<NativeStep> steps = Poll(8000, poll =>
        {
            if (poll == 1000)
                InjectImmediate(Encode(nameof(CommandCode.BABYSTEP), (byte)0, -15L));
        });

        Assert.Equal((200L, -15L), Counts(0));
        Assert.Equal(185, steps.Sum(step => step.DirHigh != 0 ? 1 : -1));
    }

    /// <summary>
    /// A board that stops in the middle of a move makes no more steps, and its stepper stays on the microstep it
    /// reached, at rest.
    /// </summary>
    [Fact]
    public void StoppingMidMoveKeepsTheMicrostepReached()
    {
        ulong ticks = (ulong)TICKS_PER_SECOND;
        Assert.True(Inject(Encode(nameof(CommandCode.MOVE), ticks, (byte)1, SchemaValue.Group([[ticks, 400L * 256, 0L]]))));
        List<NativeStep> steps = [];
        NativeStep[] buffer = new NativeStep[4096];
        for (int poll = 0; poll < 8000; poll++)
        {
            lock (NativeBoard.BoardLock)
            {
                if (poll == 5000)
                    NativeBoard.ReportStop(handle, (byte)BoardRunState.Faulted);
                NativeBoard.Advance(handle, POLL_TICKS);
                steps.AddRange(buffer.Take((int)NativeBoard.TakeSteps(handle, buffer, (uint)buffer.Length, out _)));
            }
        }

        long position;
        long microstep;
        lock (NativeBoard.BoardLock)
            position = NativeBoard.StepperPosition(handle, 0, out _, out microstep, out _);
        Assert.InRange(steps.Count, 100, 300);
        Assert.All(steps, step => Assert.True(step.Tick <= 5001 * POLL_TICKS));
        Assert.Equal(steps.Count, microstep);
        Assert.Equal(microstep * 256, position);
    }

    /// <summary>
    /// Advances the board's clock by <see cref="POLL_TICKS"/> at a time and collects its steps.
    /// </summary>
    /// <param name="polls">How many times.</param>
    /// <param name="beforePoll">Runs under <see cref="NativeBoard.BoardLock"/> before each poll, given its index.</param>
    /// <returns>The steps, in the order made.</returns>
    private List<NativeStep> Poll(int polls, Action<int>? beforePoll = null)
    {
        List<NativeStep> steps = [];
        NativeStep[] buffer = new NativeStep[4096];
        for (int poll = 0; poll < polls; poll++)
        {
            lock (NativeBoard.BoardLock)
            {
                beforePoll?.Invoke(poll);
                NativeBoard.Advance(handle, POLL_TICKS);
                uint taken = NativeBoard.TakeSteps(handle, buffer, (uint)buffer.Length, out uint lost);
                Assert.Equal(0u, lost);
                steps.AddRange(buffer.Take((int)taken));
            }
        }
        return steps;
    }

    /// <summary>
    /// Checks that stepper 0 ended at rest on a whole microstep, on the microstep its curve steps added up to.
    /// </summary>
    /// <param name="steps">Every step it made.</param>
    private void AssertAtRest(IReadOnlyList<NativeStep> steps)
    {
        long position;
        long microstep;
        lock (NativeBoard.BoardLock)
            position = NativeBoard.StepperPosition(handle, 0, out _, out microstep, out _);
        Assert.Equal(steps.Sum(step => step.DirHigh != 0 ? 1L : -1L), microstep);
        Assert.Equal(microstep * 256, position);
    }

    /// <summary>
    /// Reads a stepper's microstep counts.
    /// </summary>
    /// <param name="stepper">The board's stepper.</param>
    /// <returns>Its curves' microsteps and its babysteps.</returns>
    private (long Microstep, long Babysteps) Counts(byte stepper)
    {
        lock (NativeBoard.BoardLock)
        {
            NativeBoard.StepperPosition(handle, stepper, out _, out long microstep, out long babysteps);
            return (microstep, babysteps);
        }
    }

    /// <summary>
    /// Reads the board's run state.
    /// </summary>
    /// <returns>Its <c>RUN_STATE</c>.</returns>
    private byte RunState()
    {
        lock (NativeBoard.BoardLock)
            return NativeBoard.RunState(handle);
    }

    /// <summary>
    /// Acts on an immediate message on the board.
    /// </summary>
    /// <param name="message">The message.</param>
    private void InjectImmediate(byte[] message)
    {
        lock (NativeBoard.BoardLock)
            NativeBoard.InjectImmediate(handle, message, (nuint)message.Length);
    }

    /// <summary>
    /// Runs MOVEs on the board, back to back from tick 0, and checks each stepper's steps against the host's curves.
    /// </summary>
    /// <param name="moves">The MOVE messages, in order.</param>
    /// <returns>Every step the board made.</returns>
    private IReadOnlyList<NativeStep> RunAndCompare(IReadOnlyList<byte[]> moves)
    {
        Dictionary<int, List<(double Tick, bool Forward)>> expected = ExpectedSteps(moves, out ulong totalTicks);
        IReadOnlyList<NativeStep> steps = Run(moves, totalTicks);

        for (int stepper = 0; stepper < StepPins.Length; stepper++)
        {
            List<NativeStep> made = [.. steps.Where(step => step.StepPin == StepPins[stepper])];
            List<(double Tick, bool Forward)> wanted = expected.GetValueOrDefault(stepper) ?? [];
            Assert.True(wanted.Count == made.Count, $"Stepper {stepper}: {made.Count} steps, the curve crosses {wanted.Count} times");
            for (int i = 0; i < made.Count; i++)
            {
                Assert.Equal(wanted[i].Forward, made[i].DirHigh != 0);
                Assert.True(Math.Abs(made[i].Tick - wanted[i].Tick) <= TICK_TOLERANCE,
                    $"Stepper {stepper}, step {i}: at tick {made[i].Tick}, the curve crosses at {wanted[i].Tick:F2}");
            }

            long microstep;
            lock (NativeBoard.BoardLock)
                NativeBoard.StepperPosition(handle, (byte)stepper, out _, out microstep, out _);
            Assert.Equal(made.Sum(step => step.DirHigh != 0 ? 1L : -1L), microstep);
        }

        return steps;
    }

    /// <summary>
    /// Feeds the MOVEs into the board's buffer as it has room, polling every <see cref="POLL_TICKS"/> until they have
    /// all run, and collects its steps.
    /// </summary>
    /// <param name="moves">The MOVE messages.</param>
    /// <param name="totalTicks">How long they take together.</param>
    /// <returns>The steps, in the order made.</returns>
    private List<NativeStep> Run(IReadOnlyList<byte[]> moves, ulong totalTicks)
    {
        List<NativeStep> steps = [];
        NativeStep[] buffer = new NativeStep[4096];
        int next = 0;
        ulong ticks = 0;
        while (ticks <= totalTicks + (10 * POLL_TICKS))
        {
            while (next < moves.Count && Inject(moves[next]))
                next++;
            lock (NativeBoard.BoardLock)
            {
                NativeBoard.Advance(handle, POLL_TICKS);
                uint taken = NativeBoard.TakeSteps(handle, buffer, (uint)buffer.Length, out uint lost);
                Assert.Equal(0u, lost);
                steps.AddRange(buffer.Take((int)taken));
                // The board polls once at the end of each advance, so a step taken now was handed over by then.
                foreach (NativeStep step in buffer.Take((int)taken))
                    lastTakenAt[step] = ticks + POLL_TICKS;
            }
            ticks += POLL_TICKS;
        }

        Assert.Equal(moves.Count, next);
        lock (NativeBoard.BoardLock)
            Assert.Equal(0u, NativeBoard.BufferedCount(handle));
        return steps;
    }

    /// <summary>
    /// Where the host's curves cross halfway between microsteps, found by bisection on a fine grid, for MOVEs run back to
    /// back from tick 0 with each stepper starting on microstep 0 at rest.
    /// </summary>
    /// <param name="moves">The MOVE messages.</param>
    /// <param name="totalTicks">How long they take together.</param>
    /// <returns>Each stepper's expected steps: tick and direction.</returns>
    private static Dictionary<int, List<(double Tick, bool Forward)>> ExpectedSteps(IReadOnlyList<byte[]> moves, out ulong totalTicks)
    {
        Dictionary<int, List<(double, bool)>> steps = [];
        Dictionary<int, (double Position, double Velocity, long Microstep)> states = [];
        ulong start = 0;
        foreach (byte[] bytes in moves)
        {
            DecodedMessage move = CommunicationSchema.Decode(bytes).Value!;
            ulong duration = move["duration"].Bits;
            IReadOnlyList<ImmutableArray<RawValue>> segments = move.Entries("segments");
            int next = 0;
            for (int stepper = 0; stepper < 8; stepper++)
            {
                if ((move["steppers"].Bits & (1ul << stepper)) == 0)
                    continue;
                (double position, double velocity, long microstep) = states.GetValueOrDefault(stepper);
                List<(double, bool)> list = steps.TryGetValue(stepper, out List<(double, bool)>? existing) ? existing : steps[stepper] = [];
                ulong segmentStart = start;
                ulong elapsed = 0;
                while (elapsed < duration)
                {
                    ulong ticks = segments[next][0].Bits;
                    double end = position + (long)segments[next][1].Bits;
                    double endVelocity = (long)segments[next][2].Bits / TICKS_PER_SECOND;
                    microstep = Crossings(list, segmentStart, ticks, position, velocity, end, endVelocity, microstep);
                    position = end;
                    velocity = endVelocity;
                    segmentStart += ticks;
                    elapsed += ticks;
                    next++;
                }
                states[stepper] = (position, velocity, microstep);
            }
            start += duration;
        }

        totalTicks = start;
        return steps;
    }

    /// <summary>
    /// Adds the crossings of one segment.
    /// </summary>
    /// <param name="steps">Receives the steps.</param>
    /// <param name="startTick">Tick the segment starts at.</param>
    /// <param name="ticks">Its duration.</param>
    /// <param name="startPosition">Substeps at its start.</param>
    /// <param name="startVelocity">Substeps per tick at its start.</param>
    /// <param name="endPosition">Substeps at its end.</param>
    /// <param name="endVelocity">Substeps per tick at its end.</param>
    /// <param name="microstep">The microstep at its start.</param>
    /// <returns>The microstep at its end.</returns>
    private static long Crossings(List<(double, bool)> steps, ulong startTick, ulong ticks, double startPosition,
        double startVelocity, double endPosition, double endVelocity, long microstep)
    {
        const int grid = 4000;
        double Position(double tick) => CurveFitter.Evaluate(startPosition, startVelocity, endPosition, endVelocity, ticks, tick);
        double previous = 0;
        for (int i = 1; i <= grid; i++)
        {
            double tick = ticks * (double)i / grid;
            while (true)
            {
                double up = (microstep * 256) + 128;
                double down = (microstep * 256) - 128;
                bool forward = Position(tick) >= up;
                if (!forward && Position(tick) >= down)
                    break;
                double target = forward ? up : down;
                double low = previous;
                double high = tick;
                for (int iteration = 0; iteration < 80; iteration++)
                {
                    double middle = (low + high) / 2;
                    if ((Position(middle) >= target) == forward)
                        high = middle;
                    else
                        low = middle;
                }
                steps.Add((startTick + high, forward));
                microstep += forward ? 1 : -1;
                previous = high;
            }
            previous = tick;
        }

        return microstep;
    }

    /// <summary>
    /// Buffers a queued message on the board, to start right after the previous command.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <returns>False if the buffer is full.</returns>
    private bool Inject(byte[] message)
    {
        ulong reference = 0;
        byte[] command = CommandTiming.AfterPrevious().Prefix(message, ref reference);
        lock (NativeBoard.BoardLock)
            return NativeBoard.InjectQueued(handle, command, (nuint)command.Length) != 0;
    }

    /// <summary>
    /// Encodes a message for the board.
    /// </summary>
    /// <param name="name">The message's name.</param>
    /// <param name="values">Its values.</param>
    /// <returns>Its bytes.</returns>
    private static byte[] Encode(string name, params SchemaValue[] values)
    {
        Result<BoardMessage> message = BoardMessage.Encode(0, name, values);
        Assert.True(message.IsSuccess, message.IsError ? message.Exception!.Message : null);
        return message.Value!.Bytes.ToArray();
    }

    /// <summary>
    /// A move of the SCARA arm's X and Y axes at 50 mm/s.
    /// </summary>
    /// <param name="x">Target X in mm.</param>
    /// <param name="y">Target Y in mm.</param>
    /// <returns>The command.</returns>
    private static MoveCommand Move(double x, double y) =>
        MoveCommand.New(
            ImmutableDictionary<uint, Length>.Empty.Add(0, Length.FromMillimeters(x)).Add(1, Length.FromMillimeters(y)),
            Speed.FromMillimetersPerSecond(50)).Value!;
}
