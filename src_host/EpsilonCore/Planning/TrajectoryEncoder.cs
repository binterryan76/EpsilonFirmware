using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonCore.Planning;

/// <summary>
/// One command released by the <see cref="MotionPlanner"/>, in order, for the <see cref="TrajectoryEncoder"/>.
/// </summary>
/// <param name="Command">The command, with its <see cref="QueuedCommand.ExpectedDuration"/> set.</param>
/// <param name="Move">Its solved move, or null if it isn't a move command.</param>
public sealed record ReleasedCommand(QueuedCommand Command, Move? Move);

/// <summary>
/// Turns solved moves into the <c>MOVE</c> messages of their boards, one continuous trajectory per board stepper:
/// it samples each stepper's planned (raw) motion over time, smooths it, cuts it at each move command's end and fits
/// curves to each piece with <see cref="CurveFitter"/>.
///
/// Smoothing is a moving average of the raw position over the last <c>w</c> seconds (the machine's
/// <see cref="MotionSystem.SmoothTime"/>), so a stepper's velocity is continuous even where the solver changed it at
/// once at a junction, and its acceleration there is at most the jump over <c>w</c>. It looks back only, so the
/// encoder keeps each stepper's last <c>w</c> seconds of raw motion across releases, and the steppers lag the planned
/// position by about <c>w</c>/2 while moving. When the motion comes to rest, the last move command also carries the
/// last <c>w</c> seconds of smoothed motion (its <see cref="QueuedCommand.ExpectedDuration"/> includes them, see
/// <see cref="MotionPlanner"/>).
///
/// Each command's piece starts where the previous one ended, at the same velocity, and ends on a whole substep (a
/// whole microstep where the motion is at rest), so the board's curves join up exactly. Each command records where
/// each of its steppers ends, in substeps of the host's frame (<see cref="QueuedCommand.StepperSubstepsAtEnd"/>), so
/// the host knows where the steppers are even though they lag the plan. Pure: no queue, communicator, lock or
/// thread. Not thread safe.
/// </summary>
public sealed class TrajectoryEncoder
{
    /// <summary>
    /// One stepper's motion during a command, ready to fit.
    /// </summary>
    /// <param name="Stepper">The stepper.</param>
    /// <param name="Samples">Its smoothed motion at the board's sample times, in substeps from where the command
    /// starts.</param>
    /// <param name="Ticks">Each sample's knot tick from the command's start.</param>
    /// <param name="Positions">Each sample's knot position.</param>
    /// <param name="Velocities">Each sample's knot velocity.</param>
    private sealed record StepperMotion(IStepper Stepper, CurveSample[] Samples, ulong[] Ticks, long[] Positions, long[] Velocities);

    /// <summary>
    /// Times closer than this, in seconds, are the same sample.
    /// </summary>
    private const double SAME_TIME_SECONDS = 1e-9;

    /// <summary>
    /// Each board stepper's raw motion and where its last command left it, keyed by communicator id and board
    /// stepper.
    /// </summary>
    private readonly Dictionary<(uint CommunicatorId, byte Stepper), Track> tracks;

    /// <summary>
    /// Seconds since the encoder started (or was reset) at the end of the last released command, on the raw
    /// motion's clock: the time the next move starts.
    /// </summary>
    private double streamTime;

    /// <summary>
    /// True if the motion is at rest at <see cref="streamTime"/>, with the smoothed motion settled.
    /// </summary>
    private bool atRest = true;

    /// <summary>
    /// Makes an encoder at rest.
    /// </summary>
    public TrajectoryEncoder()
    {
        tracks = [];
    }

    /// <summary>
    /// Makes a copy of another encoder.
    /// </summary>
    /// <param name="other">The encoder to copy.</param>
    private TrajectoryEncoder(TrajectoryEncoder other)
    {
        tracks = other.tracks.ToDictionary(entry => entry.Key, entry => entry.Value.Copy());
        streamTime = other.streamTime;
        atRest = other.atRest;
    }

    /// <summary>
    /// Forgets every stepper's motion: the next move starts at rest. Used after a real stop.
    /// </summary>
    public void Reset()
    {
        tracks.Clear();
        streamTime = 0;
        atRest = true;
    }

    /// <summary>
    /// Copies the encoder, so planning can later carry on from this point (<see cref="MotionPlanner"/> keeps one per
    /// released move command for speed factor replans).
    /// </summary>
    /// <returns>An independent copy.</returns>
    public TrajectoryEncoder Copy() => new(this);

    /// <summary>
    /// Encodes the move commands of a release, in order, and moves the stream on past it. Other commands are
    /// returned unchanged; they take no time, so they run between two pieces of the trajectory.
    /// </summary>
    /// <param name="released">The released commands, in order, each move command with its solved move and its
    /// <see cref="QueuedCommand.ExpectedDuration"/> (including the smoothing tail for the last move before rest).</param>
    /// <param name="endsAtRest">True if the last move ends at rest and the last move command carries the smoothing
    /// tail.</param>
    /// <param name="smoothSeconds">The smoothing window <c>w</c> in seconds; positive.</param>
    /// <returns>The commands with their messages and <see cref="QueuedCommand.StepperSubstepsAtEnd"/>, or an error if a
    /// stepper's board is missing or a message can't be encoded.</returns>
    public Result<IReadOnlyList<QueuedCommand>> Encode(IReadOnlyList<ReleasedCommand> released, bool endsAtRest, double smoothSeconds)
    {
        // The raw motion of every stepper, and each move command's span on the raw clock.
        List<(int Index, double Start, double End, bool StartsAtRest, bool EndsAtRest)> spans = [];
        int lastMove = -1;
        for (int i = 0; i < released.Count; i++)
            if (released[i].Move is not null)
                lastMove = i;

        double time = streamTime;
        bool startsAtRest = atRest;
        for (int i = 0; i < released.Count; i++)
        {
            if (released[i].Move is not Move move || move.Points.Count < 2)
                continue;
            AppendRaw(move, released[i].Command.InitialMachine ?? released[i].Command.ResultantMachine!, time);
            double duration = move.Points[^1].Time.Seconds;
            bool tail = endsAtRest && i == lastMove;
            spans.Add((i, time, time + duration + (tail ? smoothSeconds : 0), startsAtRest, tail));
            time += duration + (tail ? smoothSeconds : 0);
            startsAtRest = false;
        }

        List<QueuedCommand> commands = [.. released.Select(entry => entry.Command)];
        foreach ((int index, double start, double end, bool fromRest, bool toRest) in spans)
        {
            ReleasedCommand entry = released[index];
            MachineStatePredicted machine = entry.Command.InitialMachine ?? entry.Command.ResultantMachine!;
            Result<(List<BoardMessage> Messages, ImmutableDictionary<(uint, byte), long> Ends)> encoded =
                EncodeSpan(entry.Move!, machine, start, end, fromRest, toRest, smoothSeconds);
            if (encoded.IsError)
                return encoded.Exception!;
            commands[index] = commands[index] with
            {
                Messages = [.. encoded.Value.Messages],
                StepperSubstepsAtEnd = encoded.Value.Ends,
            };
        }

        streamTime = time;
        atRest = spans.Count > 0 ? endsAtRest : atRest;
        foreach (Track track in tracks.Values)
            track.Trim(streamTime - smoothSeconds);
        return commands;
    }

    /// <summary>
    /// Adds a solved move's raw motion to the tracks of the steppers that a board drives.
    /// </summary>
    /// <param name="move">The move.</param>
    /// <param name="machine">The machine it starts from, for its boards.</param>
    /// <param name="start">Its start on the raw clock.</param>
    private void AppendRaw(Move move, MachineStatePredicted machine, double start)
    {
        foreach ((IStepper stepper, int index, bool isLinear) in Steppers(move))
        {
            if (Key(stepper, machine) is not (uint, byte) key)
                continue;
            if (!tracks.TryGetValue(key, out Track? track))
                tracks[key] = track = new Track();
            foreach (MovePoint point in move.Points)
                track.Add(start + point.Time.Seconds, Substeps(point, stepper, index, isLinear));
        }
    }

    /// <summary>
    /// Encodes one move command's piece of the trajectory, from <paramref name="start"/> to <paramref name="end"/> on
    /// the raw clock, for every board stepper of its move.
    /// </summary>
    /// <param name="move">The command's move.</param>
    /// <param name="machine">The machine it starts from, for its boards.</param>
    /// <param name="start">The piece's start.</param>
    /// <param name="end">The piece's end.</param>
    /// <param name="fromRest">True if the motion is at rest at its start.</param>
    /// <param name="toRest">True if the motion is at rest at its end.</param>
    /// <param name="smoothSeconds">The smoothing window.</param>
    /// <returns>The messages, each board's in order, and where each stepper ends in substeps of the host's frame; or
    /// an error if a board is missing or a message can't be encoded.</returns>
    private Result<(List<BoardMessage> Messages, ImmutableDictionary<(uint, byte), long> Ends)> EncodeSpan(Move move,
        MachineStatePredicted machine, double start, double end, bool fromRest, bool toRest, double smoothSeconds)
    {
        List<BoardMessage> messages = [];
        ImmutableDictionary<(uint, byte), long>.Builder ends = ImmutableDictionary.CreateBuilder<(uint, byte), long>();
        foreach (IGrouping<int, (IStepper Stepper, int Index, bool IsLinear)> boardSteppers in Steppers(move).GroupBy(entry => entry.Stepper.BoardId))
        {
            if (boardSteppers.Key < 0 || !machine.Entities.Boards.TryGetValue((uint)boardSteppers.Key, out Board? board))
                return new ArgumentException($"Board {boardSteppers.Key} of stepper '{boardSteppers.First().Stepper.Name}' doesn't exist in machine '{machine.Name}'.");

            double ticksPerSecond = board.ClockFrequency.Hertz;
            List<(IStepper Stepper, Track Track)> steppers = [.. boardSteppers
                .OrderBy(entry => entry.Stepper.BoardStepper)
                .Select(entry => (entry.Stepper, tracks[(board.CommunicatorId, entry.Stepper.BoardStepper!.Value)]))];
            double[] times = SampleTimes(steppers.Select(entry => entry.Track), start, end, smoothSeconds);

            List<StepperMotion> motions = [];
            foreach ((IStepper stepper, Track track) in steppers)
            {
                StepperMotion motion = Sample(stepper, track, times, fromRest, toRest, smoothSeconds, ticksPerSecond, out long endSubstep);
                ends[(board.CommunicatorId, stepper.BoardStepper!.Value)] = endSubstep;
                bool still = track.LastVelocity == 0 && motion.Velocities[^1] == 0 && motion.Positions[^1] == 0 &&
                    motion.Samples.All(sample => Math.Abs(sample.Position) <= stepper.FitTolerance * CurveFitter.SUBSTEPS_PER_MICROSTEP);
                track.LastEnd = endSubstep;
                if (still)
                    continue;
                track.LastVelocity = motion.Velocities[^1];
                motions.Add(motion);
            }

            if (motions.Count <= 0)
                continue;

            Result<List<BoardMessage>> boardMessages = EncodeBoard(board, motions, ticksPerSecond);
            if (boardMessages.IsError)
                return boardMessages.Exception!;
            messages.AddRange(boardMessages.Value!);
        }

        return (messages, ends.ToImmutable());
    }

    /// <summary>
    /// The times a board's steppers are sampled at during a piece: its two ends, and every point where a stepper's
    /// smoothed motion changes shape inside it (each raw sample, and each raw sample <c>w</c> later).
    /// </summary>
    /// <param name="tracks">The board's steppers' tracks.</param>
    /// <param name="start">The piece's start.</param>
    /// <param name="end">The piece's end.</param>
    /// <param name="smoothSeconds">The smoothing window.</param>
    /// <returns>The times in order, from <paramref name="start"/> to <paramref name="end"/>.</returns>
    private static double[] SampleTimes(IEnumerable<Track> tracks, double start, double end, double smoothSeconds)
    {
        List<double> times = [start, end];
        foreach (Track track in tracks)
            foreach (double time in track.Times)
            {
                if (time > start + SAME_TIME_SECONDS && time < end - SAME_TIME_SECONDS)
                    times.Add(time);
                double shifted = time + smoothSeconds;
                if (shifted > start + SAME_TIME_SECONDS && shifted < end - SAME_TIME_SECONDS)
                    times.Add(shifted);
            }

        times.Sort();
        List<double> unique = [times[0]];
        foreach (double time in times)
            if (time - unique[^1] > SAME_TIME_SECONDS)
                unique.Add(time);
        unique[^1] = end;
        return [.. unique];
    }

    /// <summary>
    /// Samples a stepper's smoothed motion during a piece, relative to where it starts. The piece starts where the
    /// stepper's last piece ended and ends on a whole substep (a whole microstep at rest); the rounding at both ends is
    /// spread linearly over the piece. Its first knot velocity is the last piece's last one, so the curves join up
    /// exactly as the board runs them.
    /// </summary>
    /// <param name="stepper">The stepper.</param>
    /// <param name="track">Its track.</param>
    /// <param name="times">The sample times.</param>
    /// <param name="fromRest">True if the motion is at rest at the piece's start.</param>
    /// <param name="toRest">True if the motion is at rest at the piece's end.</param>
    /// <param name="smoothSeconds">The smoothing window.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <param name="endSubstep">Receives where the piece ends, in substeps of the host's frame.</param>
    /// <returns>The samples and their knots.</returns>
    private static StepperMotion Sample(IStepper stepper, Track track, double[] times, bool fromRest, bool toRest,
        double smoothSeconds, double ticksPerSecond, out long endSubstep)
    {
        Track.Smoother smoother = track.Smooth(smoothSeconds);
        double start = times[0];
        double end = times[^1];
        double duration = end - start;

        long startSubstep = !fromRest && track.LastEnd is long lastEnd ? lastEnd : RoundAtRest(smoother.Position(start));
        endSubstep = toRest ? RoundAtRest(smoother.Position(end)) : (long)Math.Round(smoother.Position(end));
        double startOffset = startSubstep - smoother.Position(start);
        double endOffset = endSubstep - smoother.Position(end);
        double slope = duration > 0 ? (endOffset - startOffset) / duration : 0;

        CurveSample[] samples = new CurveSample[times.Length];
        for (int i = 0; i < times.Length; i++)
        {
            double ratio = duration > 0 ? (times[i] - start) / duration : 0;
            double position = smoother.Position(times[i]) + (startOffset * (1 - ratio)) + (endOffset * ratio) - startSubstep;
            samples[i] = new CurveSample(times[i], position, smoother.Velocity(times[i]) + slope);
        }

        ulong startTick = (ulong)Math.Round(start * ticksPerSecond);
        ulong[] ticks = new ulong[times.Length];
        long[] positions = new long[times.Length];
        long[] velocities = new long[times.Length];
        for (int i = 0; i < times.Length; i++)
        {
            ticks[i] = (ulong)Math.Round(times[i] * ticksPerSecond) - startTick;
            positions[i] = (long)Math.Round(samples[i].Position);
            velocities[i] = (long)Math.Round(samples[i].Velocity);
        }

        // The ends are exact: the board starts at its last velocity and the piece ends on its rounded substep.
        positions[0] = 0;
        positions[^1] = endSubstep - startSubstep;
        velocities[0] = fromRest ? 0 : track.LastVelocity;
        if (toRest)
            velocities[^1] = 0;
        return new StepperMotion(stepper, samples, ticks, positions, velocities);
    }

    /// <summary>
    /// Rounds a position at rest to the nearest whole microstep, where a board stepper at rest always is.
    /// </summary>
    /// <param name="substeps">The position in substeps.</param>
    /// <returns>The whole microstep, in substeps.</returns>
    private static long RoundAtRest(double substeps) =>
        (long)Math.Round(substeps / CurveFitter.SUBSTEPS_PER_MICROSTEP) * CurveFitter.SUBSTEPS_PER_MICROSTEP;

    /// <summary>
    /// Finds the key of a stepper's track: its board's communicator id and its board stepper.
    /// </summary>
    /// <param name="stepper">The stepper.</param>
    /// <param name="machine">A machine that has its board.</param>
    /// <returns>The key, or null if its board isn't in the machine.</returns>
    private static (uint, byte)? Key(IStepper stepper, MachineStatePredicted machine)
    {
        if (stepper.BoardId < 0 || stepper.BoardStepper is not byte boardStepper ||
            !machine.Entities.Boards.TryGetValue((uint)stepper.BoardId, out Board? board))
            return null;
        return (board.CommunicatorId, boardStepper);
    }

    /// <summary>
    /// Lists the move's steppers that a board drives, with their index among the move's linear or rotational
    /// actuators.
    /// </summary>
    /// <param name="move">The move.</param>
    /// <returns>Each driven stepper, its index and whether it is linear.</returns>
    private static IEnumerable<(IStepper Stepper, int Index, bool IsLinear)> Steppers(Move move)
    {
        for (int i = 0; i < move.KinematicSystem.ActuatorsLinear.Count; i++)
            if (move.KinematicSystem.ActuatorsLinear[i] is IStepper { BoardStepper: not null } stepper)
                yield return (stepper, i, true);
        for (int i = 0; i < move.KinematicSystem.ActuatorsRotational.Count; i++)
            if (move.KinematicSystem.ActuatorsRotational[i] is IStepper { BoardStepper: not null } stepper)
                yield return (stepper, i, false);
    }

    /// <summary>
    /// A stepper's planned position at a point, in substeps of the host's frame: its actuator's position times
    /// <see cref="IStepper.MicrostepsPerUnit"/> times <see cref="CurveFitter.SUBSTEPS_PER_MICROSTEP"/>.
    /// </summary>
    /// <param name="point">The point.</param>
    /// <param name="stepper">The stepper.</param>
    /// <param name="index">Its index among the move's linear or rotational actuators.</param>
    /// <param name="isLinear">True for a linear actuator.</param>
    /// <returns>The position in substeps.</returns>
    private static double Substeps(MovePoint point, IStepper stepper, int index, bool isLinear)
    {
        double position = isLinear
            ? point.ActuatorPositionsLinear[index]?.Meters ?? 0
            : point.ActuatorPositionsRotational[index]?.Radians ?? 0;
        return position * stepper.MicrostepsPerUnit * CurveFitter.SUBSTEPS_PER_MICROSTEP;
    }

    /// <summary>
    /// Splits one board's curves into messages: each covers the same stretch of time for every stepper, holds at most
    /// the <c>MOVE</c> message's segment count, and fits in a queued command. Each stretch is the longest that fits.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="motions">Its steppers' motions, by board stepper.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <returns>The messages in order.</returns>
    private static Result<List<BoardMessage>> EncodeBoard(Board board, List<StepperMotion> motions, double ticksPerSecond)
    {
        int last = motions[0].Samples.Length - 1;
        List<BoardMessage> messages = [];
        int start = 0;
        while (start < last)
        {
            // The whole rest, if it fits; otherwise the longest stretch that does (a single sample always does).
            Result<BoardMessage>? best = TryEncode(board, motions, start, last, ticksPerSecond);
            int end = last;
            if (best is null)
            {
                int good = start + 1;
                int bad = last;
                best = TryEncode(board, motions, start, good, ticksPerSecond);
                while (bad - good > 1)
                {
                    int middle = good + ((bad - good) / 2);
                    Result<BoardMessage>? candidate = TryEncode(board, motions, start, middle, ticksPerSecond);
                    if (candidate is null)
                    {
                        bad = middle;
                    }
                    else
                    {
                        good = middle;
                        best = candidate;
                    }
                }
                end = good;
            }

            if (best is null)
                return new InvalidOperationException($"A MOVE for board '{board.Name}' doesn't fit in a queued command even for one sample.");
            if (best.Value.IsError)
                return best.Value.Exception!;
            messages.Add(best.Value.Value!);
            start = end;
        }

        return messages;
    }

    /// <summary>
    /// Fits and encodes one stretch of a board's curves.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="motions">Its steppers' motions.</param>
    /// <param name="first">The stretch's first sample.</param>
    /// <param name="last">Its last sample.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <returns>The message (or why it couldn't be encoded), or null if it holds too many segments or bytes.</returns>
    private static Result<BoardMessage>? TryEncode(Board board, List<StepperMotion> motions, int first, int last, double ticksPerSecond)
    {
        List<SchemaValue[]> segments = [];
        byte mask = 0;
        foreach (StepperMotion motion in motions)
        {
            mask |= (byte)(1 << motion.Stepper.BoardStepper!.Value);
            IReadOnlyList<CurveSegment> fitted = CurveFitter.Fit(motion.Samples, motion.Ticks, motion.Positions,
                motion.Velocities, first, last, motion.Stepper.FitTolerance * CurveFitter.SUBSTEPS_PER_MICROSTEP, ticksPerSecond);
            segments.AddRange(fitted.Select(segment => new SchemaValue[] { segment.Ticks, segment.Position, segment.Velocity }));
            if (segments.Count > MaxSegments)
                return null;
        }

        ulong duration = motions[0].Ticks[last] - motions[0].Ticks[first];
        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.MOVE),
            duration, mask, SchemaValue.Group(segments));
        if (message.IsSuccess && message.Value!.Bytes.Length > CommandTiming.MAX_QUEUED_MESSAGE_LENGTH)
            return null;
        return message;
    }

    /// <summary>
    /// The most segments one <c>MOVE</c> message holds, from <c>protocol.def</c>.
    /// </summary>
    private static int MaxSegments =>
        CommunicationSchema.FindMessage(nameof(CommandCode.MOVE)).Value!.Items.OfType<RepeatDefinition>().First().Max;

    /// <summary>
    /// One board stepper's raw motion (its planned position over time, joined by straight lines and held constant
    /// before the first sample and after the last), and where its last piece left it on the board.
    /// </summary>
    private sealed class Track
    {
        /// <summary>
        /// Sample times on the raw clock, increasing.
        /// </summary>
        public List<double> Times { get; private init; } = [];

        /// <summary>
        /// Positions in substeps of the host's frame, one per time.
        /// </summary>
        public List<double> Positions { get; private init; } = [];

        /// <summary>
        /// Where its last piece ended, in substeps of the host's frame, or null if it has none since the last reset.
        /// </summary>
        public long? LastEnd { get; set; }

        /// <summary>
        /// Its last piece's last knot velocity, in substeps per second: the board's velocity for it when the next
        /// piece starts. 0 if it was left out of its last command (it was still).
        /// </summary>
        public long LastVelocity { get; set; }

        /// <summary>
        /// Copies the track.
        /// </summary>
        /// <returns>An independent copy.</returns>
        public Track Copy() => new()
        {
            Times = [.. Times],
            Positions = [.. Positions],
            LastEnd = LastEnd,
            LastVelocity = LastVelocity,
        };

        /// <summary>
        /// Adds a sample after the others; a sample at the same time as the last replaces it.
        /// </summary>
        /// <param name="time">Its time.</param>
        /// <param name="position">Its position.</param>
        public void Add(double time, double position)
        {
            if (Times.Count > 0 && time - Times[^1] <= SAME_TIME_SECONDS)
            {
                Positions[^1] = position;
                return;
            }
            Times.Add(time);
            Positions.Add(position);
        }

        /// <summary>
        /// Forgets the samples that smoothing no longer needs: all before <paramref name="from"/> except the last one
        /// before it.
        /// </summary>
        /// <param name="from">The earliest time smoothing will look at.</param>
        public void Trim(double from)
        {
            int keepFrom = 0;
            while (keepFrom + 1 < Times.Count && Times[keepFrom + 1] <= from)
                keepFrom++;
            Times.RemoveRange(0, keepFrom);
            Positions.RemoveRange(0, keepFrom);
        }

        /// <summary>
        /// Makes the smoothed motion of the track as it is now.
        /// </summary>
        /// <param name="smoothSeconds">The smoothing window; positive.</param>
        /// <returns>The smoother.</returns>
        public Smoother Smooth(double smoothSeconds) => new(this, smoothSeconds);

        /// <summary>
        /// A track's moving average over the last <c>w</c> seconds: position (the integral of the raw position over the
        /// window, over <c>w</c>) and velocity (the raw position's change over the window, over <c>w</c>).
        /// </summary>
        public sealed class Smoother
        {
            private readonly double[] times;
            private readonly double[] positions;
            private readonly double[] integrals;
            private readonly double window;

            /// <summary>
            /// Makes the smoother of a track.
            /// </summary>
            /// <param name="track">The track; not empty.</param>
            /// <param name="window">The window in seconds; positive.</param>
            public Smoother(Track track, double window)
            {
                times = [.. track.Times];
                positions = [.. track.Positions];
                this.window = window;
                integrals = new double[times.Length];
                for (int i = 1; i < times.Length; i++)
                    integrals[i] = integrals[i - 1] + ((positions[i] + positions[i - 1]) / 2 * (times[i] - times[i - 1]));
            }

            /// <summary>
            /// The smoothed position at a time.
            /// </summary>
            /// <param name="time">The time.</param>
            /// <returns>The position in substeps.</returns>
            public double Position(double time) => (Integral(time) - Integral(time - window)) / window;

            /// <summary>
            /// The smoothed velocity at a time.
            /// </summary>
            /// <param name="time">The time.</param>
            /// <returns>The velocity in substeps per second.</returns>
            public double Velocity(double time) => (Raw(time) - Raw(time - window)) / window;

            /// <summary>
            /// The raw position at a time.
            /// </summary>
            /// <param name="time">The time.</param>
            /// <returns>The position in substeps.</returns>
            private double Raw(double time)
            {
                if (time <= times[0])
                    return positions[0];
                if (time >= times[^1])
                    return positions[^1];
                int i = Segment(time);
                double ratio = (time - times[i]) / (times[i + 1] - times[i]);
                return positions[i] + ((positions[i + 1] - positions[i]) * ratio);
            }

            /// <summary>
            /// The integral of the raw position from the first sample to a time (negative before it).
            /// </summary>
            /// <param name="time">The time.</param>
            /// <returns>The integral in substep seconds.</returns>
            private double Integral(double time)
            {
                if (time <= times[0])
                    return (time - times[0]) * positions[0];
                if (time >= times[^1])
                    return integrals[^1] + ((time - times[^1]) * positions[^1]);
                int i = Segment(time);
                double raw = Raw(time);
                return integrals[i] + ((positions[i] + raw) / 2 * (time - times[i]));
            }

            /// <summary>
            /// Finds the segment a time is in.
            /// </summary>
            /// <param name="time">A time strictly between the first and last samples.</param>
            /// <returns>The index of the sample that starts its segment.</returns>
            private int Segment(double time)
            {
                int index = Array.BinarySearch(times, time);
                if (index >= 0)
                    return Math.Min(index, times.Length - 2);
                return (~index) - 1;
            }
        }
    }
}
