using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Communication;
using EpsilonCore.Extrusion;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Motion.Shaping;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Planning;

/// <summary>
/// One command released by the <see cref="MotionPlanner"/>, in order, for the <see cref="TrajectoryEncoder"/>.
/// </summary>
/// <param name="Command">The command, solved.</param>
/// <param name="Move">Its solved move, or null if it isn't a move command.</param>
public sealed record ReleasedCommand(QueuedCommand Command, Move? Move);

/// <summary>
/// One entry of the stream the <see cref="TrajectoryEncoder"/> makes, in the order the boards run them: a
/// <see cref="TrajectorySlice"/> or a released command.
/// </summary>
/// <param name="Command">The slice or command.</param>
/// <param name="Move">For a move command, its solved move; otherwise null.</param>
/// <param name="Continuation">For a move command at a <see cref="QueuedCommand.IsStreamBoundary"/>, a copy of the
/// encoder as it stood right after it, to carry the motion on from there (see
/// <see cref="MotionPlanner.ContinueAfter"/>); otherwise null.</param>
public sealed record StreamEntry(QueuedCommand Command, Move? Move, TrajectoryEncoder? Continuation);

/// <summary>
/// Turns released commands into the stream the boards run: <see cref="TrajectorySlice"/>s cut from one continuous
/// trajectory per board stepper, with the commands placed between them at their times.
///
/// Each stepper's planned (raw) motion is sampled over time and smoothed with a moving average over the last
/// <c>w</c> seconds (the machine's <see cref="MotionSystem.SmoothTime"/>), so its velocity is continuous even where
/// the solver changed it at once at a junction, and its acceleration there is at most the jump over <c>w</c>. The
/// average looks back only, so the steppers follow the plan <c>w</c>/2 late (the smoothing's delay) and take <c>w</c>
/// to settle once the plan stops. A command planned at time <c>t</c> is placed at <c>t</c> + <c>w</c>/2, where the
/// steppers are: a move command (with no messages of its own and no duration, see <see cref="MotionPlanner"/>) right
/// after the slice that passes its end, so it resolves once that has run, and any other command at a cut between two
/// slices. A command that takes time or needs the machine at rest waits until the motion has settled.
///
/// Slices are cut at the same times on every board: at every command that isn't a move, and otherwise as long as fits
/// one queued <c>MOVE</c> per board and <see cref="MAX_SLICE_SECONDS"/>; a full slice is cut at a move command's end
/// instead if one falls in its second half, so the stream can be planned again from there. Each slice starts where
/// the last one ended, at the same velocity, and ends on a whole substep (a whole microstep where the motion comes to
/// rest), so the board's curves join up exactly; each records where its steppers end, in substeps of the host's frame
/// (<see cref="QueuedCommand.StepperSubstepsAtEnd"/>). The motion after the last released move depends on the moves
/// that come next, so while the motion goes on, the stream is only emitted up to the last move command's end it
/// reaches, and the rest (with the commands in it, <see cref="Held"/>) waits for the next release. So the stream handed
/// on always ends where it can be planned again from (<see cref="QueuedCommand.IsStreamBoundary"/>), or at rest.
///
/// An <see cref="Extruder"/>'s stepper is smoothed over the extruder's <see cref="Extruder.PressureAdvanceSmoothTime"/>
/// instead, with its raw motion moved earlier by half the difference from <c>w</c>, so it still follows the plan
/// <c>w</c>/2 late; a longer window therefore needs that much of the motion ahead (<see cref="Lookahead"/>), so motion
/// from rest starts that much later and settles that much later. While the toolhead moves and the extruder pushes
/// filament forward, its raw position is advanced by <see cref="Extruder.PressureAdvance"/> times its speed (pressure
/// advance); the smoothing turns the jumps in that advance at junctions into ramps. An actuator with an
/// <see cref="InputShaper"/> (<see cref="MotionSystem.InputShapers"/>) has its raw motion replaced by the shaper's
/// weighted, delayed copies of it before the box window, moved earlier by the shaper's centroid so it too follows the
/// plan <c>w</c>/2 late. Each stepper's filter is its <see cref="Kernel"/>. Pure: no queue, communicator, lock or
/// thread. Not thread safe.
/// </summary>
public sealed class TrajectoryEncoder
{
    /// <summary>
    /// A command waiting for its place in the stream.
    /// </summary>
    /// <param name="Time">Its time on the encoder's clock, in seconds.</param>
    /// <param name="Command">The command.</param>
    /// <param name="Move">Its solved move, for a move command.</param>
    /// <param name="RawEnd">For a move command, when its planned motion ends on the encoder's clock.</param>
    /// <param name="EndsAtRest">For a move command, true if the motion comes to rest at its end.</param>
    /// <param name="NeedsRest">True for a command that needs the machine at rest.</param>
    /// <param name="Duration">How long the command takes on the boards, in seconds.</param>
    private sealed record PendingCommand(double Time, QueuedCommand Command, Move? Move, double RawEnd, bool EndsAtRest,
        bool NeedsRest, double Duration);

    /// <summary>
    /// One stepper's motion during a slice, ready to fit.
    /// </summary>
    /// <param name="Stepper">The stepper.</param>
    /// <param name="Samples">Its smoothed motion at the slice's sample times, in substeps from where the slice
    /// starts.</param>
    /// <param name="Ticks">Each sample's knot tick from the slice's start.</param>
    /// <param name="Positions">Each sample's knot position.</param>
    /// <param name="Velocities">Each sample's knot velocity.</param>
    private sealed record StepperMotion(IStepper Stepper, CurveSample[] Samples, ulong[] Ticks, long[] Positions, long[] Velocities);

    /// <summary>
    /// A slice, built but not yet emitted.
    /// </summary>
    /// <param name="Messages">One <c>MOVE</c> per board with a stepper that moves.</param>
    /// <param name="Ends">Where every stepper ends, in substeps of the host's frame.</param>
    /// <param name="Velocities">The end velocity of each stepper that moves, in substeps per second.</param>
    private sealed record BuiltSlice(List<BoardMessage> Messages, ImmutableDictionary<(uint, byte), long> Ends,
        Dictionary<(uint, byte), long> Velocities);

    /// <summary>
    /// How a track's raw motion becomes the stepper's: the input shaper's impulses (or one impulse, without a shaper),
    /// each followed by a box window, with the raw samples kept <see cref="Shift"/> earlier than planned so the stepper
    /// follows the plan half the machine's window late, whatever its filter.
    /// </summary>
    /// <param name="Window">The box window, in seconds: the machine's <see cref="MotionSystem.SmoothTime"/>, or an
    /// extruder's <see cref="Extruder.PressureAdvanceSmoothTime"/>.</param>
    /// <param name="MachineWindow">The machine's <see cref="MotionSystem.SmoothTime"/>, in seconds.</param>
    /// <param name="Shaper">The actuator's input shaper, or null.</param>
    private sealed record Kernel(double Window, double MachineWindow, InputShaper? Shaper)
    {
        /// <summary>
        /// The impulses: each one's weight (adding up to 1) and delay in seconds, the first at 0.
        /// </summary>
        public (double[] Weights, double[] Delays) Impulses => Shaper?.Impulses() ?? ([1.0], [0.0]);

        /// <summary>
        /// How much earlier than planned the raw samples are kept, in seconds: the filter's delay (the impulses'
        /// centroid plus half the window) less half the machine's window.
        /// </summary>
        public double Shift
        {
            get
            {
                (double[] weights, double[] delays) = Impulses;
                return weights.Zip(delays, (weight, delay) => weight * delay).Sum() + ((Window - MachineWindow) / 2);
            }
        }

        /// <summary>
        /// How far back the filter looks, in seconds: the last impulse's delay plus the window.
        /// </summary>
        public double Span => Impulses.Delays[^1] + Window;

        /// <summary>
        /// How long after the planned motion stops the stepper's motion is at rest, in seconds.
        /// </summary>
        public double SettleAfter => Span - Shift;

        /// <summary>
        /// The offsets after a raw sample where the filtered motion has a corner: each impulse's delay, and that plus the
        /// window.
        /// </summary>
        public double[] Corners => [.. Impulses.Delays.SelectMany(delay => new[] { delay, delay + Window })];
    }

    /// <summary>
    /// The longest slice, in seconds, so a replan never has to keep much more than the frozen window.
    /// </summary>
    public const double MAX_SLICE_SECONDS = 0.5;

    /// <summary>
    /// Times closer than this, in seconds, are the same sample.
    /// </summary>
    private const double SAME_TIME_SECONDS = 1e-9;

    /// <summary>
    /// Each board stepper's raw motion and where its last slice left it, keyed by communicator id and board stepper.
    /// </summary>
    private readonly Dictionary<(uint CommunicatorId, byte Stepper), Track> tracks;

    /// <summary>
    /// The commands waiting for their place in the stream, in order.
    /// </summary>
    private readonly Queue<PendingCommand> pending;

    /// <summary>
    /// When the raw motion known so far ends, on the encoder's clock.
    /// </summary>
    private double rawEnd;

    /// <summary>
    /// How far the stream has been emitted, on the encoder's clock.
    /// </summary>
    private double emitted;

    /// <summary>
    /// When the raw motion last moved, on the encoder's clock, or negative infinity if it never has.
    /// </summary>
    private double motionEnd = double.NegativeInfinity;

    /// <summary>
    /// True if the raw motion known so far ends at rest, so it is known for all time.
    /// </summary>
    private bool rawAtRest = true;

    /// <summary>
    /// When the last placed command ends, on the encoder's clock: the next one can't come before it.
    /// </summary>
    private double lastCommandEnd;

    /// <summary>
    /// True if the last emitted move command was a stream boundary (or none has been emitted since a reset).
    /// </summary>
    private bool lastMoveIsBoundary = true;

    /// <summary>
    /// The machine after the last emitted command: the state of the slices that follow it.
    /// </summary>
    private MachineStatePredicted? state;

    /// <summary>
    /// Creates an encoder with no motion, at rest.
    /// </summary>
    public TrajectoryEncoder()
    {
        tracks = [];
        pending = [];
    }

    /// <summary>
    /// Copies another encoder as it stood right after a move command it emitted, without the raw motion after that
    /// move's end or any held commands.
    /// </summary>
    /// <param name="other">The encoder.</param>
    /// <param name="move">The move command, as it was pending.</param>
    private TrajectoryEncoder(TrajectoryEncoder other, PendingCommand move)
    {
        tracks = other.tracks.ToDictionary(entry => entry.Key,
            entry => entry.Value.CopyUntil(move.RawEnd - entry.Value.Kernel.Shift + SAME_TIME_SECONDS));
        pending = [];
        rawEnd = move.RawEnd;
        emitted = other.emitted;
        motionEnd = Math.Min(other.motionEnd, move.RawEnd);
        rawAtRest = move.EndsAtRest;
        lastCommandEnd = move.Time;
        lastMoveIsBoundary = true;
        state = move.Command.ResultantMachine ?? other.state;
    }

    /// <summary>
    /// The commands released but held back until more of the motion is known, in order.
    /// </summary>
    public IReadOnlyList<QueuedCommand> Held => [.. pending.Select(entry => entry.Command)];

    /// <summary>
    /// Forgets every stepper's motion and every held command: the next motion starts from rest.
    /// </summary>
    public void Reset()
    {
        tracks.Clear();
        pending.Clear();
        rawEnd = 0;
        emitted = 0;
        motionEnd = double.NegativeInfinity;
        rawAtRest = true;
        lastCommandEnd = 0;
        lastMoveIsBoundary = true;
        state = null;
    }

    /// <summary>
    /// Adds released commands, in order, and emits as much of the stream as is known.
    /// </summary>
    /// <param name="released">The commands, in order: each move command with its solved move. Every move but the
    /// last ends moving, into the next.</param>
    /// <param name="endsAtRest">True if the last move ends at rest; false if more moves follow it.</param>
    /// <returns>The stream's next entries, in order, or an error if a slice can't be built (a stepper's board isn't in
    /// the machine, or a <c>MOVE</c> doesn't fit a queued command even for the shortest piece).</returns>
    public Result<IReadOnlyList<StreamEntry>> Encode(IReadOnlyList<ReleasedCommand> released, bool endsAtRest)
    {
        int lastMove = -1;
        for (int i = 0; i < released.Count; i++)
            if (released[i].Move is not null)
                lastMove = i;

        for (int i = 0; i < released.Count; i++)
            Add(released[i], endsAtRest && i == lastMove);

        return Emit();
    }

    /// <summary>
    /// Adds one released command: a move's raw motion and its place in the stream, or another command's place.
    /// </summary>
    /// <param name="released">The command.</param>
    /// <param name="toRest">For a move, true if the motion comes to rest at its end.</param>
    private void Add(ReleasedCommand released, bool toRest)
    {
        QueuedCommand command = released.Command;
        MachineStatePredicted machine = command.InitialMachine ?? command.ResultantMachine!;
        state ??= machine;
        double window = machine.MotionSystem.SmoothTime.Seconds;
        double delay = window / 2;
        double settleAfter = SettleAfter(machine);

        if (released.Move is Move move)
        {
            // Motion from rest starts once everything sent so far has run, and late enough that the extruders' motion,
            // moved earlier by the lookahead, starts after it too.
            if (rawAtRest)
                rawEnd = Math.Max(rawEnd, Math.Max(emitted, lastCommandEnd) + Lookahead(machine));
            if (move.Points.Count >= 2)
            {
                AppendRaw(move, machine, rawEnd);
                rawEnd += move.Points[^1].Time.Seconds;
                motionEnd = rawEnd;
            }
            rawAtRest = toRest;
            double time = Math.Max(rawEnd + delay, lastCommandEnd);
            pending.Enqueue(new PendingCommand(time, command, move, rawEnd, toRest, NeedsRest: false, Duration: 0));
            lastCommandEnd = time;
            return;
        }

        bool needsRest = NeedsRest(command);
        bool settled = rawAtRest && rawEnd >= motionEnd + settleAfter - SAME_TIME_SECONDS;
        double placed = needsRest
            ? Math.Max(motionEnd + settleAfter, rawEnd)
            : settled ? rawEnd : rawEnd + delay;
        placed = Math.Max(placed, Math.Max(lastCommandEnd, emitted));
        double duration = Math.Max(0, command.ExpectedDuration.Seconds);
        pending.Enqueue(new PendingCommand(placed, command, null, 0, false, needsRest, duration));
        lastCommandEnd = placed + duration;

        // Nothing moves while a command that needs rest runs, so the next motion starts after it.
        if (needsRest || duration > 0)
            rawEnd = Math.Max(rawEnd, lastCommandEnd);
    }

    /// <summary>
    /// True for a command the board can't run while the steppers move: one that needs zero velocity, a conditional
    /// command, or one that takes time.
    /// </summary>
    /// <param name="command">A command that isn't a move.</param>
    /// <returns>True if it needs the machine at rest.</returns>
    private static bool NeedsRest(QueuedCommand command) =>
        command.Command.RequiresZeroVelocity || command.Command is IConditionalCommand || command.ExpectedDuration > Duration.Zero;

    /// <summary>
    /// Emits slices and commands until the rest of the stream depends on motion that isn't known yet.
    /// </summary>
    /// <returns>The emitted entries, in order, or an error if a slice can't be built.</returns>
    private Result<IReadOnlyList<StreamEntry>> Emit()
    {
        List<StreamEntry> output = [];
        while (true)
        {
            while (pending.Count > 0 && pending.Peek().Time <= emitted + SAME_TIME_SECONDS)
                output.Add(EmitCommand(pending.Dequeue()));

            if (state is null)
                break;
            double settle = motionEnd + SettleAfter(state);
            if (rawAtRest && emitted >= settle - SAME_TIME_SECONDS)
            {
                // Nothing moves until the next command.
                if (pending.Count <= 0)
                    break;
                emitted = pending.Peek().Time;
                continue;
            }

            // While the motion goes on, the stream is emitted up to the last move command's end it reaches, so it
            // always stops at a point it can be planned again from; the rest waits for the next moves.
            double forced = pending.FirstOrDefault(entry => entry.Move is null)?.Time ?? double.PositiveInfinity;
            double known = rawEnd - Lookahead(state);
            double reachable = rawAtRest
                ? settle
                : pending.Where(entry => entry.Move is not null && entry.Time <= known + SAME_TIME_SECONDS)
                    .Select(entry => entry.Time).DefaultIfEmpty(emitted).Max();
            double end = Math.Min(forced, reachable);
            if (end <= emitted + SAME_TIME_SECONDS)
                break;

            Result<double> cut = ChooseCut(end, rawAtRest ? settle : double.PositiveInfinity);
            if (cut.IsError)
                return cut.Exception!;
            double cutAt = cut.Value;

            Result<StreamEntry> slice = EmitSlice(cutAt, rawAtRest && cutAt >= settle - SAME_TIME_SECONDS);
            if (slice.IsError)
                return slice.Exception!;
            output.Add(slice.Value!);
        }

        return output;
    }

    /// <summary>
    /// Emits a command at its place in the stream.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>Its stream entry.</returns>
    private StreamEntry EmitCommand(PendingCommand command)
    {
        bool atCut = command.Time >= emitted - SAME_TIME_SECONDS;
        state = command.Command.ResultantMachine ?? state;

        if (command.Move is Move move)
        {
            // Once the motion has settled, planning again starts from rest, which needs no copy of the encoder.
            bool settled = rawAtRest && emitted >= motionEnd + SettleAfter(state!) - SAME_TIME_SECONDS;
            lastMoveIsBoundary = atCut || settled;
            QueuedCommand marker = command.Command with { ExpectedDuration = Duration.Zero, IsStreamBoundary = lastMoveIsBoundary };
            return new StreamEntry(marker, move, atCut && !settled ? new TrajectoryEncoder(this, command) : null);
        }

        // A command that takes time runs between two slices.
        emitted = Math.Max(emitted, command.Time + command.Duration);
        QueuedCommand placed = command.Command with { IsStreamBoundary = atCut && (command.NeedsRest || lastMoveIsBoundary) };
        return new StreamEntry(placed, null, null);
    }

    /// <summary>
    /// Chooses where the next slice ends: as late as fits, up to <paramref name="end"/>.
    /// </summary>
    /// <param name="end">The latest it can end: the next command that isn't a move, where the motion settles, or the
    /// last move command's end within the known motion.</param>
    /// <param name="settle">When the motion settles, or positive infinity if it goes on.</param>
    /// <returns>The cut time, or an error if no slice can be built.</returns>
    private Result<double> ChooseCut(double end, double settle)
    {
        double limit = Math.Min(end, emitted + MAX_SLICE_SECONDS);
        List<double> moveEnds = [.. pending.Where(entry => entry.Move is not null && entry.Time > emitted + SAME_TIME_SECONDS &&
            entry.Time <= limit + SAME_TIME_SECONDS).Select(entry => entry.Time)];
        double[] times = SampleTimes(emitted, limit, moveEnds);

        Result<(bool Fits, BuiltSlice? Slice)> whole = BuildSlice(times, times.Length - 1, limit >= settle - SAME_TIME_SECONDS);
        if (whole.IsError)
            return whole.Exception!;
        double cut;
        if (whole.Value.Fits)
        {
            if (limit >= end - SAME_TIME_SECONDS)
                return end;
            cut = limit;
        }
        else
        {
            // The longest that fits (a single stretch between samples always does).
            int good = 1;
            int bad = times.Length - 1;
            while (bad - good > 1)
            {
                int middle = good + ((bad - good) / 2);
                Result<(bool Fits, BuiltSlice? Slice)> candidate = BuildSlice(times, middle, false);
                if (candidate.IsError)
                    return candidate.Exception!;
                if (!candidate.Value.Fits)
                    bad = middle;
                else
                    good = middle;
            }
            cut = times[good];
        }

        // A full slice ends at a move command's end in its second half instead, so the stream can be planned again from
        // there.
        double half = emitted + ((cut - emitted) / 2);
        double moveEnd = moveEnds.Where(time => time > half && time < cut - SAME_TIME_SECONDS).DefaultIfEmpty(double.NaN).Max();
        if (!double.IsNaN(moveEnd))
            cut = moveEnd;
        return cut;
    }

    /// <summary>
    /// The times to sample a slice at, the same for every stepper: the slice's ends, every raw sample in it, every raw
    /// sample each of its track's <see cref="Kernel.Corners"/> later (where the smoothed motion has its corners) and
    /// every move command's end, so a cut can fall exactly on one.
    /// </summary>
    /// <param name="start">The slice's start.</param>
    /// <param name="end">The latest it can end.</param>
    /// <param name="moveEnds">The move commands' times between the two.</param>
    /// <returns>The sorted times, from <paramref name="start"/> to <paramref name="end"/>.</returns>
    private double[] SampleTimes(double start, double end, List<double> moveEnds)
    {
        List<double> times = [start, end, .. moveEnds];
        foreach (Track track in tracks.Values)
        {
            double[] corners = track.Kernel.Corners;
            foreach (double time in track.Times)
                foreach (double corner in corners)
                {
                    double shifted = time + corner;
                    if (shifted > start + SAME_TIME_SECONDS && shifted < end - SAME_TIME_SECONDS)
                        times.Add(shifted);
                }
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
    /// Emits the slice from <see cref="emitted"/> to <paramref name="cut"/>.
    /// </summary>
    /// <param name="cut">Where it ends.</param>
    /// <param name="toRest">True if the motion comes to rest at its end.</param>
    /// <returns>Its stream entry, or an error if it can't be built.</returns>
    private Result<StreamEntry> EmitSlice(double cut, bool toRest)
    {
        double[] times = SampleTimes(emitted, cut, []);
        Result<(bool Fits, BuiltSlice? Slice)> built = BuildSlice(times, times.Length - 1, toRest);
        if (built.IsError)
            return built.Exception!;
        if (built.Value.Slice is not BuiltSlice slice)
            return new InvalidOperationException($"The trajectory slice from {emitted:0.####} s to {cut:0.####} s doesn't fit one MOVE per board.");

        foreach (((uint, byte) key, long end) in slice.Ends)
            tracks[key].LastEnd = end;
        foreach (((uint, byte) key, long velocity) in slice.Velocities)
            tracks[key].LastVelocity = velocity;

        QueuedCommand command = new(ErrorLevel.Success, "Trajectory slice", new TrajectorySlice(emitted, cut), state, state)
        {
            ExpectedDuration = Duration.FromSeconds(cut - emitted),
            Messages = [.. slice.Messages],
            StepperSubstepsAtEnd = slice.Ends,
            IsStreamBoundary = false,
        };
        emitted = cut;
        foreach (Track track in tracks.Values)
            track.Trim(emitted - track.Kernel.Span);
        return new StreamEntry(command, null, null);
    }

    /// <summary>
    /// Builds a slice over the first samples of <paramref name="times"/>, without changing anything.
    /// </summary>
    /// <param name="times">The sample times, starting at <see cref="emitted"/>.</param>
    /// <param name="last">The index of the slice's last sample.</param>
    /// <param name="toRest">True if the motion comes to rest at its end.</param>
    /// <returns>Whether it fits one <c>MOVE</c> per board, and the slice if it does, or an error if a stepper's board
    /// isn't in the machine.</returns>
    private Result<(bool Fits, BuiltSlice? Slice)> BuildSlice(double[] times, int last, bool toRest)
    {
        double[] sliceTimes = times[..(last + 1)];
        List<BoardMessage> messages = [];
        ImmutableDictionary<(uint, byte), long>.Builder ends = ImmutableDictionary.CreateBuilder<(uint, byte), long>();
        Dictionary<(uint, byte), long> velocities = [];
        foreach (IGrouping<uint, KeyValuePair<(uint CommunicatorId, byte Stepper), Track>> boardTracks in tracks.GroupBy(entry => entry.Key.CommunicatorId))
        {
            Board? board = state!.Entities.Boards.Values.FirstOrDefault(candidate => candidate.CommunicatorId == boardTracks.Key);
            if (board is null)
                return new ArgumentException($"Communicator {boardTracks.Key} of stepper '{boardTracks.First().Value.Stepper.Name}' has no board in machine '{state.Name}'.");

            double ticksPerSecond = board.ClockFrequency.Hertz;
            List<StepperMotion> motions = [];
            foreach (((uint, byte) key, Track track) in boardTracks.OrderBy(entry => entry.Key.Stepper))
            {
                StepperMotion motion = Sample(track, sliceTimes, toRest, ticksPerSecond, out long endSubstep);
                ends[key] = endSubstep;
                bool still = track.LastVelocity == 0 && motion.Velocities[^1] == 0 && motion.Positions[^1] == 0 &&
                    motion.Samples.All(sample => Math.Abs(sample.Position) <= track.Stepper.FitTolerance * CurveFitter.SUBSTEPS_PER_MICROSTEP);
                if (still)
                    continue;
                velocities[key] = motion.Velocities[^1];
                motions.Add(motion);
            }

            if (motions.Count <= 0)
                continue;
            Result<BoardMessage>? message = TryEncode(board, motions, ticksPerSecond);
            if (message is null)
                return (false, null);
            if (message.Value.IsError)
                return message.Value.Exception!;
            messages.Add(message.Value.Value!);
        }

        return (true, new BuiltSlice(messages, ends.ToImmutable(), velocities));
    }

    /// <summary>
    /// Samples a stepper's smoothed motion for a slice, making it start where its last slice ended (at the same
    /// velocity) and end on a whole substep, or a whole microstep if the motion comes to rest. The rounding is spread
    /// linearly over the slice.
    /// </summary>
    /// <param name="track">The stepper's track.</param>
    /// <param name="times">The slice's sample times.</param>
    /// <param name="toRest">True if the motion comes to rest at the slice's end.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <param name="endSubstep">Where the stepper ends, in substeps of the host's frame.</param>
    /// <returns>The stepper's motion, relative to the slice's start.</returns>
    private static StepperMotion Sample(Track track, double[] times, bool toRest, double ticksPerSecond, out long endSubstep)
    {
        Track.Smoother smoother = track.Smoothed;
        double start = times[0];
        double end = times[^1];
        double duration = end - start;

        long startSubstep = track.LastEnd ?? RoundAtRest(smoother.Position(start));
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

        // The ends are exact: the board starts at its last velocity and the slice ends on its rounded substep.
        positions[0] = 0;
        positions[^1] = endSubstep - startSubstep;
        velocities[0] = track.LastVelocity;
        if (toRest)
            velocities[^1] = 0;
        return new StepperMotion(track.Stepper, samples, ticks, positions, velocities);
    }

    /// <summary>
    /// Rounds a position in substeps to the nearest whole microstep.
    /// </summary>
    /// <param name="substeps">The position, in substeps.</param>
    /// <returns>The nearest whole microstep, in substeps.</returns>
    private static long RoundAtRest(double substeps) =>
        (long)Math.Round(substeps / CurveFitter.SUBSTEPS_PER_MICROSTEP) * CurveFitter.SUBSTEPS_PER_MICROSTEP;

    /// <summary>
    /// Adds a move's raw motion to the tracks of its board steppers.
    /// </summary>
    /// <param name="move">The solved move.</param>
    /// <param name="machine">The machine the move starts from, for its boards.</param>
    /// <param name="start">When the move starts, on the encoder's clock.</param>
    private void AppendRaw(Move move, MachineStatePredicted machine, double start)
    {
        double window = machine.MotionSystem.SmoothTime.Seconds;
        foreach ((IStepper stepper, int index, bool isLinear) in Steppers(move))
        {
            if (Key(stepper, machine) is not (uint, byte) key)
                continue;
            Extruder? extruder = isLinear && move.KinematicSystem.ExtrusionActuatorsLinear[index]
                ? machine.Entities.Extruders.Values.FirstOrDefault(candidate => candidate.ActuatorId == ((IActuator)stepper).Id)
                : null;
            Kernel kernel = extruder is not null
                ? new Kernel(extruder.PressureAdvanceSmoothTime.Seconds, window, null)
                : new Kernel(window, window, machine.MotionSystem.InputShapers.GetValueOrDefault(new ActuatorKey(isLinear, ((IActuator)stepper).Id)));
            double shift = kernel.Shift;
            if (!tracks.TryGetValue(key, out Track? track))
                tracks[key] = track = new Track(stepper, kernel);
            else if (track.Kernel != kernel)
                track.Rebase(kernel, start - shift);

            // Pressure advance: K times the filament speed, while the toolhead moves and the extruder pushes forward.
            double advance = extruder is not null && PushesFilament(move, extruder, machine) ? extruder.PressureAdvance.Seconds : 0;
            foreach (MovePoint point in move.Points)
            {
                double position = Substeps(point, stepper, index, isLinear);
                if (advance > 0)
                    position += advance * (point.ActuatorPositionDerivatives1Linear[index]?.Meters ?? 0) *
                        point.ActualDsDt.PerSecond * stepper.MicrostepsPerUnit * CurveFitter.SUBSTEPS_PER_MICROSTEP;
                track.Add(start + point.Time.Seconds - shift, position);
            }
        }
    }

    /// <summary>
    /// Whether pressure advance applies to an extruder during a move: the toolhead moves (an axis that isn't a filament
    /// axis changes) and the extruder's filament axis moves forward. Retracts, unretracts and filament-only moves are
    /// left alone.
    /// </summary>
    /// <param name="move">The move.</param>
    /// <param name="extruder">The extruder.</param>
    /// <param name="machine">The machine the move starts from.</param>
    /// <returns>True if the extruder's motion is advanced.</returns>
    private static bool PushesFilament(Move move, Extruder extruder, MachineStatePredicted machine)
    {
        CompositeKinematicSystem system = move.KinematicSystem;
        int axis = system.AxisIdsLinear.IndexOf(extruder.AxisId);
        if (axis < 0 || !(move.AxisComponentDistancesLinear[axis]?.Meters > 0))
            return false;
        double linearPrecision = machine.MotionSystem.Precisions.PrecisionLinear.Meters;
        double rotationalPrecision = machine.MotionSystem.Precisions.PrecisionRotational.Radians;
        for (int i = 0; i < system.AxisIdsLinear.Count; i++)
            if (!system.ExtrusionAxesLinear[i] && Math.Abs(move.AxisComponentDistancesLinear[i]?.Meters ?? 0) > linearPrecision)
                return true;
        return move.AxisComponentDistancesRotational.Any(distance => Math.Abs(distance?.Radians ?? 0) > rotationalPrecision);
    }

    /// <summary>
    /// How much longer than planned a run of moves from rest to rest takes in the stream: the motion settles
    /// <see cref="SettleAfter"/> after the plan stops, and starts the <see cref="Lookahead"/> late. Previews add it to
    /// the last move before rest.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The extra time.</returns>
    public static Duration RestTime(MachineStatePredicted machine) =>
        Duration.FromSeconds(SettleAfter(machine) + Lookahead(machine));

    /// <summary>
    /// How much of the raw motion ahead of a time the smoothed motion at that time depends on: the largest
    /// <see cref="Kernel.Shift"/> of the machine's kernels, or 0.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The lookahead, in seconds.</returns>
    private static double Lookahead(MachineStatePredicted machine) =>
        Math.Max(0, Kernels(machine).Max(kernel => kernel.Shift));

    /// <summary>
    /// How long after the raw motion stops every stepper's smoothed motion is at rest: the largest
    /// <see cref="Kernel.SettleAfter"/> of the machine's kernels.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The time, in seconds.</returns>
    private static double SettleAfter(MachineStatePredicted machine) =>
        Kernels(machine).Max(kernel => kernel.SettleAfter);

    /// <summary>
    /// Every kernel a machine's steppers can be smoothed with: the plain box window, each extruder's window and each
    /// shaped actuator's shaper.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The kernels, at least the plain one.</returns>
    private static IEnumerable<Kernel> Kernels(MachineStatePredicted machine)
    {
        double window = machine.MotionSystem.SmoothTime.Seconds;
        yield return new Kernel(window, window, null);
        foreach (Extruder extruder in machine.Entities.Extruders.Values)
            yield return new Kernel(extruder.PressureAdvanceSmoothTime.Seconds, window, null);
        foreach (InputShaper shaper in machine.MotionSystem.InputShapers.Values)
            yield return new Kernel(window, window, shaper);
    }

    /// <summary>
    /// Finds a stepper's key: its board's communicator id and its board stepper.
    /// </summary>
    /// <param name="stepper">The stepper.</param>
    /// <param name="machine">The machine, for its boards.</param>
    /// <returns>The key, or null if no board drives it.</returns>
    private static (uint, byte)? Key(IStepper stepper, MachineStatePredicted machine)
    {
        if (stepper.BoardId < 0 || stepper.BoardStepper is not byte boardStepper ||
            !machine.Entities.Boards.TryGetValue((uint)stepper.BoardId, out Board? board))
            return null;
        return (board.CommunicatorId, boardStepper);
    }

    /// <summary>
    /// The steppers of a move's kinematic system that a board drives, with their actuator index.
    /// </summary>
    /// <param name="move">The move.</param>
    /// <returns>Each stepper, its actuator index and whether it is linear.</returns>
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
    /// A stepper's position at a point, in substeps of the host's frame.
    /// </summary>
    /// <param name="point">The point.</param>
    /// <param name="stepper">The stepper.</param>
    /// <param name="index">Its actuator index.</param>
    /// <param name="isLinear">True if it drives a linear actuator.</param>
    /// <returns>The position in substeps.</returns>
    private static double Substeps(MovePoint point, IStepper stepper, int index, bool isLinear)
    {
        double position = isLinear
            ? point.ActuatorPositionsLinear[index]?.Meters ?? 0
            : point.ActuatorPositionsRotational[index]?.Radians ?? 0;
        return position * stepper.MicrostepsPerUnit * CurveFitter.SUBSTEPS_PER_MICROSTEP;
    }

    /// <summary>
    /// Fits a board's steppers over a whole slice and encodes their <c>MOVE</c>.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="motions">Its moving steppers, lowest board stepper first.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <returns>The message, an error if it can't be encoded, or null if it has too many segments or doesn't fit a
    /// queued command.</returns>
    private static Result<BoardMessage>? TryEncode(Board board, List<StepperMotion> motions, double ticksPerSecond)
    {
        int last = motions[0].Samples.Length - 1;
        List<SchemaValue[]> segments = [];
        byte mask = 0;
        foreach (StepperMotion motion in motions)
        {
            mask |= (byte)(1 << motion.Stepper.BoardStepper!.Value);
            IReadOnlyList<CurveSegment> fitted = CurveFitter.Fit(motion.Samples, motion.Ticks, motion.Positions,
                motion.Velocities, 0, last, motion.Stepper.FitTolerance * CurveFitter.SUBSTEPS_PER_MICROSTEP, ticksPerSecond);
            segments.AddRange(fitted.Select(segment => new SchemaValue[] { segment.Ticks, segment.Position, segment.Velocity }));
            if (segments.Count > MaxSegments)
                return null;
        }

        ulong duration = motions[0].Ticks[last];
        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.MOVE),
            duration, mask, SchemaValue.Group(segments));
        if (message.IsSuccess && message.Value!.Bytes.Length > CommandTiming.MAX_QUEUED_MESSAGE_LENGTH)
            return null;
        return message;
    }

    /// <summary>
    /// The most segments one <c>MOVE</c> holds, from the schema.
    /// </summary>
    private static int MaxSegments =>
        CommunicationSchema.FindMessage(nameof(CommandCode.MOVE)).Value!.Items.OfType<RepeatDefinition>().First().Max;

    /// <summary>
    /// A board stepper's raw motion (its recent samples, held constant before the first and after the last) and where
    /// its last slice left it.
    /// </summary>
    /// <param name="stepper">The stepper.</param>
    /// <param name="stepper">The stepper.</param>
    /// <param name="kernel">How its motion is filtered.</param>
    private sealed class Track(IStepper stepper, Kernel kernel)
    {
        /// <summary>
        /// The smoother over the current samples, built when first needed after they change.
        /// </summary>
        private Smoother? smoother;

        /// <summary>
        /// The stepper.
        /// </summary>
        public IStepper Stepper { get; } = stepper;

        /// <summary>
        /// The raw samples' times on the encoder's clock, in order.
        /// </summary>
        public List<double> Times { get; private init; } = [];

        /// <summary>
        /// The raw samples' positions, in substeps of the host's frame.
        /// </summary>
        public List<double> Positions { get; private init; } = [];

        /// <summary>
        /// How the stepper's raw motion is filtered; the raw samples are kept <see cref="Kernel.Shift"/> earlier than
        /// planned.
        /// </summary>
        public Kernel Kernel { get; private set; } = kernel;

        /// <summary>
        /// Where the last slice left the stepper, in substeps of the host's frame, or null if it hasn't been in one.
        /// </summary>
        public long? LastEnd { get; set; }

        /// <summary>
        /// The stepper's velocity where the last slice left it, in substeps per second.
        /// </summary>
        public long LastVelocity { get; set; }

        /// <summary>
        /// The smoothed motion over the current samples.
        /// </summary>
        public Smoother Smoothed => smoother ??= new Smoother(this);

        /// <summary>
        /// Copies the track, keeping only samples up to a time.
        /// </summary>
        /// <param name="until">The last time to keep.</param>
        /// <returns>The copy.</returns>
        public Track CopyUntil(double until)
        {
            int count = 0;
            while (count < Times.Count && Times[count] <= until)
                count++;
            return new Track(Stepper, Kernel)
            {
                Times = Times.GetRange(0, count),
                Positions = Positions.GetRange(0, count),
                LastEnd = LastEnd,
                LastVelocity = LastVelocity,
            };
        }

        /// <summary>
        /// Changes the kernel of a track at rest: its samples are replaced by one at its last position, before the
        /// samples that will be added.
        /// </summary>
        /// <param name="kernel">The new kernel.</param>
        /// <param name="first">The time of the first sample that will be added.</param>
        public void Rebase(Kernel kernel, double first)
        {
            if (Positions.Count > 0)
            {
                double last = Positions[^1];
                Times.Clear();
                Positions.Clear();
                Times.Add(first - (10 * SAME_TIME_SECONDS));
                Positions.Add(last);
            }
            Kernel = kernel;
            smoother = null;
        }

        /// <summary>
        /// Adds a raw sample; one at the same time as the last replaces it.
        /// </summary>
        /// <param name="time">Its time on the encoder's clock.</param>
        /// <param name="position">Its position in substeps.</param>
        public void Add(double time, double position)
        {
            smoother = null;
            if (Times.Count > 0 && time - Times[^1] <= SAME_TIME_SECONDS)
            {
                Positions[^1] = position;
                return;
            }
            Times.Add(time);
            Positions.Add(position);
        }

        /// <summary>
        /// Drops samples that no longer affect the smoothed motion from a time on, keeping the last one before it.
        /// </summary>
        /// <param name="from">The earliest time still needed.</param>
        public void Trim(double from)
        {
            int keepFrom = 0;
            while (keepFrom + 1 < Times.Count && Times[keepFrom + 1] <= from)
                keepFrom++;
            if (keepFrom <= 0)
                return;
            smoother = null;
            Times.RemoveRange(0, keepFrom);
            Positions.RemoveRange(0, keepFrom);
        }

        /// <summary>
        /// The filtered motion of a track: the weighted sum, over its kernel's impulses, of the average of the raw position
        /// over the window before each impulse's delay.
        /// </summary>
        public sealed class Smoother
        {
            /// <summary>
            /// The raw samples' times.
            /// </summary>
            private readonly double[] times;

            /// <summary>
            /// The raw samples' positions.
            /// </summary>
            private readonly double[] positions;

            /// <summary>
            /// The integral of the raw position from the first sample to each sample.
            /// </summary>
            private readonly double[] integrals;

            /// <summary>
            /// The box window, in seconds.
            /// </summary>
            private readonly double window;

            /// <summary>
            /// The impulses' weights.
            /// </summary>
            private readonly double[] weights;

            /// <summary>
            /// The impulses' delays, in seconds.
            /// </summary>
            private readonly double[] delays;

            /// <summary>
            /// Builds the smoother over a track's samples, with its kernel.
            /// </summary>
            /// <param name="track">The track, with at least one sample.</param>
            public Smoother(Track track)
            {
                times = [.. track.Times];
                positions = [.. track.Positions];
                window = track.Kernel.Window;
                (weights, delays) = track.Kernel.Impulses;
                integrals = new double[times.Length];
                for (int i = 1; i < times.Length; i++)
                    integrals[i] = integrals[i - 1] + ((positions[i] + positions[i - 1]) / 2 * (times[i] - times[i - 1]));
            }

            /// <summary>
            /// The smoothed position at a time.
            /// </summary>
            /// <param name="time">The time on the encoder's clock.</param>
            /// <returns>The position in substeps.</returns>
            public double Position(double time)
            {
                double sum = 0;
                for (int i = 0; i < weights.Length; i++)
                    sum += weights[i] * (Integral(time - delays[i]) - Integral(time - delays[i] - window));
                return sum / window;
            }

            /// <summary>
            /// The smoothed velocity at a time.
            /// </summary>
            /// <param name="time">The time on the encoder's clock.</param>
            /// <returns>The velocity in substeps per second.</returns>
            public double Velocity(double time)
            {
                double sum = 0;
                for (int i = 0; i < weights.Length; i++)
                    sum += weights[i] * (Raw(time - delays[i]) - Raw(time - delays[i] - window));
                return sum / window;
            }

            /// <summary>
            /// The raw position at a time, linear between samples and constant outside them.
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
            /// <returns>The integral in substep-seconds.</returns>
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
            /// The index of the sample at or before a time inside the samples.
            /// </summary>
            /// <param name="time">The time.</param>
            /// <returns>The index, at most the second to last.</returns>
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
