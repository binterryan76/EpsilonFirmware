using EpsilonCore.Commands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Communication;
using EpsilonCore.Planning;
using EpsilonCore.Tests.Fakes;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Cross tests of the firmware's step generation (<c>src_mcu/core/src/motion.cpp</c>) against the host's curves: MOVEs
/// built by <see cref="MoveEncoder"/> (or by hand) go straight into a simulated board's buffer, its clock is advanced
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
    /// Step pins of the board's steppers 0 and 1 (each direction pin is the next pin).
    /// </summary>
    private static readonly byte[] StepPins = [10, 12];

    private readonly int handle;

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
            Assert.True(Inject(Encode(nameof(CommandCode.CONFIG_STEPPER), stepper, StepPins[stepper], (byte)(StepPins[stepper] + 1), (byte)255, false, false)));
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
    /// The SCARA arm's moves, as the planner sends them, step exactly where their curves cross each half microstep.
    /// </summary>
    [Fact]
    public void PlannedMovesStepWhereTheCurvesCross()
    {
        MotionPlanner planner = new(TestMachines.ScaraWithDrivers(40, 10));
        List<QueuedCommand> released = [];
        foreach (ICommand move in new[] { Move(30, 20), Move(-10, 45), Move(25, -30) })
            released.AddRange(planner.Plan(move).ReadyToSend);
        released.AddRange(planner.Flush());

        RunAndCompare([.. released.SelectMany(command => command.Messages).Select(message => message.Bytes.ToArray())]);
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
            position = NativeBoard.StepperPosition(handle, 0, out _, out microstep);
        Assert.InRange(steps.Count, 100, 300);
        Assert.All(steps, step => Assert.True(step.Tick <= 5001 * POLL_TICKS));
        Assert.Equal(steps.Count, microstep);
        Assert.Equal(microstep * 256, position);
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
                NativeBoard.StepperPosition(handle, (byte)stepper, out _, out microstep);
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
