using EpsilonProtocol;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonMotion;

/// <summary>
/// The constants of <see cref="TrajectoryEncoder{TItem, TState}"/>, which don't depend on its type parameters.
/// </summary>
public static class TrajectoryEncoder
{
    /// <summary>
    /// The longest slice, in seconds, so a replan never has to keep much more than the frozen window.
    /// </summary>
    public const double MAX_SLICE_SECONDS = 0.5;

    /// <summary>
    /// The name of the message a slice sends to each board, in <c>protocol.def</c>.
    /// </summary>
    public const string MOVE_MESSAGE = "MOVE";

    /// <summary>
    /// Times closer than this, in seconds, are the same sample.
    /// </summary>
    internal const double SAME_TIME_SECONDS = 1e-9;
}

/// <summary>
/// Turns items (moves and other commands, in order) into the stream the boards run: slices
/// (<see cref="SliceEntry{TItem, TState}"/>) cut from one continuous trajectory per board stepper, with the items placed
/// between them at their times (<see cref="PlacedEntry{TItem, TState}"/>).
///
/// Each stepper's planned (raw) motion is sampled over time and smoothed with a moving average over the last
/// <c>w</c> seconds (the machine's <see cref="MotionConfig.SmoothTime"/>), so its velocity is continuous even where
/// the solver changed it at once at a junction, and its acceleration there is at most the jump over <c>w</c>. The
/// average looks back only, so the steppers follow the plan <c>w</c>/2 late (the smoothing's delay) and take <c>w</c>
/// to settle once the plan stops. An item planned at time <c>t</c> is placed at <c>t</c> + <c>w</c>/2, where the
/// steppers are: a move (a point in time with no duration of its own) right after the slice that passes its end, so it
/// resolves once that has run, and any other item at a cut between two slices. An item that takes time or needs the
/// machine at rest waits until the motion has settled.
///
/// Slices are cut at the same times on every board: at every item that isn't a move, and otherwise as long as fits
/// one queued <c>MOVE</c> per board and <see cref="TrajectoryEncoder.MAX_SLICE_SECONDS"/>; a full slice is cut at a
/// move's end instead if one falls in its second half, so the stream can be planned again from there. Each slice starts
/// where the last one ended, at the same velocity, and ends on a whole substep (a whole microstep where the motion
/// comes to rest), so the board's curves join up exactly; each records where its steppers end, in substeps of the
/// host's frame (<see cref="SliceEntry{TItem, TState}.SubstepsAtEnd"/>). The motion after the last move depends on the
/// moves that come next, so while the motion goes on, the stream is only emitted up to the last move's end it reaches,
/// and the rest (with the items in it, <see cref="Held"/>) waits for the next call. So the stream handed on always ends
/// where it can be planned again from (<see cref="PlacedEntry{TItem, TState}.IsStreamBoundary"/>), or at rest.
///
/// A stepper with its own <see cref="StepperPath.SmoothTime"/> (an extruder's) is smoothed over that window instead,
/// with its raw motion moved earlier by half the difference from <c>w</c>, so it still follows the plan <c>w</c>/2
/// late; a longer window therefore needs that much of the motion ahead (<see cref="MotionConfig.Lookahead"/>), so
/// motion from rest starts that much later and settles that much later. While its
/// <see cref="StepperPath.PressureAdvance"/> is positive, its raw position is advanced by that times its speed
/// (pressure advance); the smoothing turns the jumps in that advance at junctions into ramps. A stepper with an
/// <see cref="InputShaper"/> has its raw motion replaced by the shaper's weighted, delayed copies of it before the box
/// window, moved earlier by the shaper's centroid so it too follows the plan <c>w</c>/2 late. Each stepper's filter is
/// its <see cref="Kernel"/>. Pure: no queue, communicator, lock or thread. Not thread safe.
/// </summary>
/// <typeparam name="TItem">What the caller places in the stream; handed back unchanged.</typeparam>
/// <typeparam name="TState">The caller's machine state; the encoder only reads settings from it, through the function
/// it is created with, and hands it back on each slice.</typeparam>
public sealed class TrajectoryEncoder<TItem, TState> where TState : class
{
    /// <summary>
    /// An item waiting for its place in the stream.
    /// </summary>
    /// <param name="Time">Its time on the encoder's clock, in seconds.</param>
    /// <param name="Item">The item.</param>
    /// <param name="IsMove">True for a move.</param>
    /// <param name="RawEnd">For a move, when its planned motion ends on the encoder's clock.</param>
    /// <param name="EndsAtRest">For a move, true if the motion comes to rest at its end.</param>
    /// <param name="NeedsRest">True for an item that needs the machine at rest.</param>
    /// <param name="Duration">How long the item takes on the boards, in seconds.</param>
    private sealed record PendingItem(double Time, StreamItem<TItem, TState> Item, bool IsMove, double RawEnd, bool EndsAtRest,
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
    private sealed record StepperMotion(StepperInfo Stepper, CurveSample[] Samples, ulong[] Ticks, long[] Positions, long[] Velocities);

    /// <summary>
    /// A slice, built but not yet emitted.
    /// </summary>
    /// <param name="Messages">One <c>MOVE</c> per board with a stepper that moves.</param>
    /// <param name="Ends">Where every stepper ends, in substeps of the host's frame.</param>
    /// <param name="Velocities">The end velocity of each stepper that moves, in substeps per second.</param>
    private sealed record BuiltSlice(List<BoardMessage> Messages, ImmutableDictionary<(uint, byte), long> Ends,
        Dictionary<(uint, byte), long> Velocities);

    /// <summary>
    /// Times closer than this, in seconds, are the same sample.
    /// </summary>
    private const double SAME_TIME_SECONDS = TrajectoryEncoder.SAME_TIME_SECONDS;

    /// <summary>
    /// Reads the settings the encoder needs from a state.
    /// </summary>
    private readonly Func<TState, MotionConfig> configOf;

    /// <summary>
    /// Each board stepper's raw motion and where its last slice left it, keyed by communicator id and board stepper.
    /// </summary>
    private readonly Dictionary<(uint CommunicatorId, byte Stepper), Track> tracks;

    /// <summary>
    /// The items waiting for their place in the stream, in order.
    /// </summary>
    private readonly Queue<PendingItem> pending;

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
    /// When the last placed item ends, on the encoder's clock: the next one can't come before it.
    /// </summary>
    private double lastCommandEnd;

    /// <summary>
    /// True if the last emitted move was a stream boundary (or none has been emitted since a reset).
    /// </summary>
    private bool lastMoveIsBoundary = true;

    /// <summary>
    /// The machine after the last emitted item: the state of the slices that follow it.
    /// </summary>
    private TState? state;

    /// <summary>
    /// Creates an encoder with no motion, at rest.
    /// </summary>
    /// <param name="configOf">Reads the settings the encoder needs from a state. Called often, so it should be
    /// cheap (EpsilonCore caches its results).</param>
    public TrajectoryEncoder(Func<TState, MotionConfig> configOf)
    {
        this.configOf = configOf;
        tracks = [];
        pending = [];
    }

    /// <summary>
    /// Copies another encoder as it stood right after a move it emitted, without the raw motion after that move's end
    /// or any held items.
    /// </summary>
    /// <param name="other">The encoder.</param>
    /// <param name="move">The move, as it was pending.</param>
    private TrajectoryEncoder(TrajectoryEncoder<TItem, TState> other, PendingItem move)
    {
        configOf = other.configOf;
        tracks = other.tracks.ToDictionary(entry => entry.Key,
            entry => entry.Value.CopyUntil(move.RawEnd - entry.Value.Kernel.Shift + SAME_TIME_SECONDS));
        pending = [];
        rawEnd = move.RawEnd;
        emitted = other.emitted;
        motionEnd = Math.Min(other.motionEnd, move.RawEnd);
        rawAtRest = move.EndsAtRest;
        lastCommandEnd = move.Time;
        lastMoveIsBoundary = true;
        state = move.Item.After ?? other.state;
    }

    /// <summary>
    /// The items handed in but held back until more of the motion is known, in order.
    /// </summary>
    public IReadOnlyList<TItem> Held => [.. pending.Select(entry => entry.Item.Item)];

    /// <summary>
    /// Forgets every stepper's motion and every held item: the next motion starts from rest.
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
    /// Adds items, in order, and emits as much of the stream as is known.
    /// </summary>
    /// <param name="items">The items, in order. Every move but the last ends moving, into the next.</param>
    /// <param name="endsAtRest">True if the last move ends at rest; false if more moves follow it.</param>
    /// <returns>The stream's next entries, in order, or an error if a slice can't be built (a stepper's board has no
    /// clock in the <see cref="MotionConfig"/>, or a <c>MOVE</c> doesn't fit a queued command even for the shortest
    /// piece).</returns>
    public Result<IReadOnlyList<StreamEntry<TItem, TState>>> Encode(IReadOnlyList<StreamItem<TItem, TState>> items, bool endsAtRest)
    {
        int lastMove = -1;
        for (int i = 0; i < items.Count; i++)
            if (items[i] is MoveItem<TItem, TState>)
                lastMove = i;

        for (int i = 0; i < items.Count; i++)
            Add(items[i], endsAtRest && i == lastMove);

        return Emit();
    }

    /// <summary>
    /// Adds one item: a move's raw motion and its place in the stream, or another item's place.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="toRest">For a move, true if the motion comes to rest at its end.</param>
    /// <exception cref="ArgumentException">Thrown if the item is neither a <see cref="MoveItem{TItem, TState}"/> nor a
    /// <see cref="CommandItem{TItem, TState}"/>.</exception>
    private void Add(StreamItem<TItem, TState> item, bool toRest)
    {
        MotionConfig config = configOf(item.Before);
        state ??= item.Before;
        double window = config.SmoothTime.Seconds;
        double delay = window / 2;
        double settleAfter = config.SettleAfter;

        if (item is MoveItem<TItem, TState> move)
        {
            // Motion from rest starts once everything sent so far has run, and late enough that the extruders' motion,
            // moved earlier by the lookahead, starts after it too.
            if (rawAtRest)
                rawEnd = Math.Max(rawEnd, Math.Max(emitted, lastCommandEnd) + config.Lookahead);
            if (move.Times.Length >= 2)
            {
                AppendRaw(move, config, rawEnd);
                rawEnd += move.Times[^1];
                motionEnd = rawEnd;
            }
            rawAtRest = toRest;
            double time = Math.Max(rawEnd + delay, lastCommandEnd);
            pending.Enqueue(new PendingItem(time, item, IsMove: true, rawEnd, toRest, NeedsRest: false, Duration: 0));
            lastCommandEnd = time;
            return;
        }

        if (item is not CommandItem<TItem, TState> command)
            throw new ArgumentException($"Unknown stream item {item.GetType().Name}.", nameof(item));
        bool needsRest = command.NeedsRest;
        bool settled = rawAtRest && rawEnd >= motionEnd + settleAfter - SAME_TIME_SECONDS;
        double placed = needsRest
            ? Math.Max(motionEnd + settleAfter, rawEnd)
            : settled ? rawEnd : rawEnd + delay;
        placed = Math.Max(placed, Math.Max(lastCommandEnd, emitted));
        double duration = Math.Max(0, command.Duration.Seconds);
        pending.Enqueue(new PendingItem(placed, item, IsMove: false, 0, false, needsRest, duration));
        lastCommandEnd = placed + duration;

        // Nothing moves while an item that needs rest runs, so the next motion starts after it.
        if (needsRest || duration > 0)
            rawEnd = Math.Max(rawEnd, lastCommandEnd);
    }

    /// <summary>
    /// Emits slices and items until the rest of the stream depends on motion that isn't known yet.
    /// </summary>
    /// <returns>The emitted entries, in order, or an error if a slice can't be built.</returns>
    private Result<IReadOnlyList<StreamEntry<TItem, TState>>> Emit()
    {
        List<StreamEntry<TItem, TState>> output = [];
        while (true)
        {
            while (pending.Count > 0 && pending.Peek().Time <= emitted + SAME_TIME_SECONDS)
                output.Add(EmitItem(pending.Dequeue()));

            if (state is null)
                break;
            double settle = motionEnd + configOf(state).SettleAfter;
            if (rawAtRest && emitted >= settle - SAME_TIME_SECONDS)
            {
                // Nothing moves until the next command.
                if (pending.Count <= 0)
                    break;
                emitted = pending.Peek().Time;
                continue;
            }

            // While the motion goes on, the stream is emitted up to the last move's end it reaches, so it always stops
            // at a point it can be planned again from; the rest waits for the next moves.
            double forced = pending.FirstOrDefault(entry => !entry.IsMove)?.Time ?? double.PositiveInfinity;
            double known = rawEnd - configOf(state).Lookahead;
            double reachable = rawAtRest
                ? settle
                : pending.Where(entry => entry.IsMove && entry.Time <= known + SAME_TIME_SECONDS)
                    .Select(entry => entry.Time).DefaultIfEmpty(emitted).Max();
            double end = Math.Min(forced, reachable);
            if (end <= emitted + SAME_TIME_SECONDS)
                break;

            Result<(double Cut, BuiltSlice Slice)> cut = ChooseCut(end, rawAtRest ? settle : double.PositiveInfinity);
            if (cut.IsError)
                return cut.Exception!;
            output.Add(EmitSlice(cut.Value.Cut, cut.Value.Slice));
        }

        return output;
    }

    /// <summary>
    /// Emits an item at its place in the stream.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>Its stream entry.</returns>
    private PlacedEntry<TItem, TState> EmitItem(PendingItem item)
    {
        bool atCut = item.Time >= emitted - SAME_TIME_SECONDS;
        state = item.Item.After ?? state;

        if (item.IsMove)
        {
            // Once the motion has settled, planning again starts from rest, which needs no copy of the encoder.
            bool settled = rawAtRest && emitted >= motionEnd + configOf(state!).SettleAfter - SAME_TIME_SECONDS;
            lastMoveIsBoundary = atCut || settled;
            return new PlacedEntry<TItem, TState>(item.Item.Item, IsMove: true, lastMoveIsBoundary,
                atCut && !settled ? new TrajectoryEncoder<TItem, TState>(this, item) : null);
        }

        // An item that takes time runs between two slices.
        emitted = Math.Max(emitted, item.Time + item.Duration);
        return new PlacedEntry<TItem, TState>(item.Item.Item, IsMove: false,
            atCut && (item.NeedsRest || lastMoveIsBoundary), null);
    }

    /// <summary>
    /// Chooses where the next slice ends, as late as fits, up to <paramref name="end"/>, and builds it. The slice
    /// returned is the one that was checked to fit, over the same samples, so it is emitted as built.
    /// </summary>
    /// <param name="end">The latest it can end: the next item that isn't a move, where the motion settles, or the last
    /// move's end within the known motion.</param>
    /// <param name="settle">When the motion settles, or positive infinity if it goes on.</param>
    /// <returns>The cut time and the slice that ends there, or an error if no slice can be built.</returns>
    private Result<(double Cut, BuiltSlice Slice)> ChooseCut(double end, double settle)
    {
        double limit = Math.Min(end, emitted + TrajectoryEncoder.MAX_SLICE_SECONDS);
        List<double> moveEnds = [.. pending.Where(entry => entry.IsMove && entry.Time > emitted + SAME_TIME_SECONDS &&
            entry.Time <= limit + SAME_TIME_SECONDS).Select(entry => entry.Time)];
        double[] times = SampleTimes(emitted, limit, moveEnds);

        Result<(bool Fits, BuiltSlice? Slice)> whole = BuildSlice(times, times.Length - 1, limit >= settle - SAME_TIME_SECONDS);
        if (whole.IsError)
            return whole.Exception!;
        int good;
        BuiltSlice? goodSlice;
        if (whole.Value.Slice is BuiltSlice wholeSlice)
        {
            if (limit >= end - SAME_TIME_SECONDS)
                return (end, wholeSlice);
            good = times.Length - 1;
            goodSlice = wholeSlice;
        }
        else
        {
            // The longest that fits (a single stretch between samples always does).
            good = 1;
            goodSlice = null;
            int bad = times.Length - 1;
            while (bad - good > 1)
            {
                int middle = good + ((bad - good) / 2);
                Result<(bool Fits, BuiltSlice? Slice)> candidate = BuildSlice(times, middle, false);
                if (candidate.IsError)
                    return candidate.Exception!;
                if (candidate.Value.Slice is BuiltSlice fitting)
                {
                    good = middle;
                    goodSlice = fitting;
                }
                else
                    bad = middle;
            }
        }

        // A full slice ends at a move's end in its second half instead, if that fits too, so the stream can be planned
        // again from there.
        double cut = times[good];
        double half = emitted + ((cut - emitted) / 2);
        double moveEnd = moveEnds.Where(time => time > half && time < cut - SAME_TIME_SECONDS).DefaultIfEmpty(double.NaN).Max();
        if (!double.IsNaN(moveEnd))
        {
            int index = Array.FindIndex(times, time => Math.Abs(time - moveEnd) <= SAME_TIME_SECONDS);
            if (index > 0)
            {
                Result<(bool Fits, BuiltSlice? Slice)> atMoveEnd = BuildSlice(times, index, false);
                if (atMoveEnd.IsError)
                    return atMoveEnd.Exception!;
                if (atMoveEnd.Value.Slice is BuiltSlice fitting)
                    return (times[index], fitting);
            }
        }

        if (goodSlice is null)
        {
            Result<(bool Fits, BuiltSlice? Slice)> single = BuildSlice(times, good, false);
            if (single.IsError)
                return single.Exception!;
            if (single.Value.Slice is not BuiltSlice fitting)
                return new InvalidOperationException($"The trajectory slice from {emitted:0.####} s to {cut:0.####} s doesn't fit one MOVE per board.");
            goodSlice = fitting;
        }
        return (cut, goodSlice);
    }

    /// <summary>
    /// The times to sample a slice at, the same for every stepper: the slice's ends, every raw sample in it, every raw
    /// sample each of its track's <see cref="Kernel.Corners"/> later (where the smoothed motion has its corners) and
    /// every move's end, so a cut can fall exactly on one.
    /// </summary>
    /// <param name="start">The slice's start.</param>
    /// <param name="end">The latest it can end.</param>
    /// <param name="moveEnds">The moves' times between the two.</param>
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
    /// Emits a slice built by <see cref="ChooseCut"/>, from <see cref="emitted"/> to <paramref name="cut"/>.
    /// </summary>
    /// <param name="cut">Where it ends.</param>
    /// <param name="slice">The slice.</param>
    /// <returns>Its stream entry.</returns>
    private SliceEntry<TItem, TState> EmitSlice(double cut, BuiltSlice slice)
    {
        foreach (((uint, byte) key, long end) in slice.Ends)
            tracks[key].LastEnd = end;
        foreach (((uint, byte) key, long velocity) in slice.Velocities)
            tracks[key].LastVelocity = velocity;

        SliceEntry<TItem, TState> entry = new(emitted, cut, state!, slice.Messages, slice.Ends);
        emitted = cut;
        foreach (Track track in tracks.Values)
            track.Trim(emitted - track.Kernel.Span);
        return entry;
    }

    /// <summary>
    /// Builds a slice over the first samples of <paramref name="times"/>, without changing anything.
    /// </summary>
    /// <param name="times">The sample times, starting at <see cref="emitted"/>.</param>
    /// <param name="last">The index of the slice's last sample.</param>
    /// <param name="toRest">True if the motion comes to rest at its end.</param>
    /// <returns>Whether it fits one <c>MOVE</c> per board, and the slice if it does, or an error if a stepper's board
    /// has no clock in the <see cref="MotionConfig"/>.</returns>
    private Result<(bool Fits, BuiltSlice? Slice)> BuildSlice(double[] times, int last, bool toRest)
    {
        double[] sliceTimes = times[..(last + 1)];
        List<BoardMessage> messages = [];
        ImmutableDictionary<(uint, byte), long>.Builder ends = ImmutableDictionary.CreateBuilder<(uint, byte), long>();
        Dictionary<(uint, byte), long> velocities = [];
        MotionConfig config = configOf(state!);
        foreach (IGrouping<uint, KeyValuePair<(uint CommunicatorId, byte Stepper), Track>> boardTracks in tracks.GroupBy(entry => entry.Key.CommunicatorId))
        {
            if (!config.BoardClocks.TryGetValue(boardTracks.Key, out Frequency clock))
                return new ArgumentException($"Communicator {boardTracks.Key} of stepper '{boardTracks.First().Value.Stepper.Name}' has no board clock in the motion settings.");

            double ticksPerSecond = clock.Hertz;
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
            Result<BoardMessage>? message = TryEncode(boardTracks.Key, motions, ticksPerSecond);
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
    /// <param name="config">The settings of the machine the move starts from.</param>
    /// <param name="start">When the move starts, on the encoder's clock.</param>
    private void AppendRaw(MoveItem<TItem, TState> move, MotionConfig config, double start)
    {
        double window = config.SmoothTime.Seconds;
        foreach (StepperPath path in move.Steppers)
        {
            (uint, byte) key = path.Stepper.Key;
            Kernel kernel = new(path.SmoothTime?.Seconds ?? window, window, path.Shaper);
            double shift = kernel.Shift;
            if (!tracks.TryGetValue(key, out Track? track))
                tracks[key] = track = new Track(path.Stepper, kernel);
            else if (track.Kernel != kernel)
                track.Rebase(kernel, start - shift);

            // Pressure advance: K times the stepper's speed.
            double advance = path.PressureAdvance.Seconds;
            for (int i = 0; i < move.Times.Length; i++)
            {
                double position = path.Positions[i];
                if (advance > 0)
                    position += advance * path.Velocities[i];
                track.Add(start + move.Times[i] - shift, position);
            }
        }
    }

    /// <summary>
    /// Fits a board's steppers over a whole slice and encodes their <c>MOVE</c>.
    /// </summary>
    /// <param name="communicatorId">The board's communicator id.</param>
    /// <param name="motions">Its moving steppers, lowest board stepper first.</param>
    /// <param name="ticksPerSecond">The board's clock rate.</param>
    /// <returns>The message, an error if it can't be encoded, or null if it has too many segments or doesn't fit a
    /// queued command.</returns>
    private static Result<BoardMessage>? TryEncode(uint communicatorId, List<StepperMotion> motions, double ticksPerSecond)
    {
        int last = motions[0].Samples.Length - 1;
        List<SchemaValue[]> segments = [];
        byte mask = 0;
        foreach (StepperMotion motion in motions)
        {
            mask |= (byte)(1 << motion.Stepper.Slot);
            IReadOnlyList<CurveSegment> fitted = CurveFitter.Fit(motion.Samples, motion.Ticks, motion.Positions,
                motion.Velocities, 0, last, motion.Stepper.FitTolerance * CurveFitter.SUBSTEPS_PER_MICROSTEP, ticksPerSecond);
            segments.AddRange(fitted.Select(segment => new SchemaValue[] { segment.Ticks, segment.Position, segment.Velocity }));
            if (segments.Count > MaxSegments)
                return null;
        }

        ulong duration = motions[0].Ticks[last];
        Result<BoardMessage> message = BoardMessage.Encode(communicatorId, TrajectoryEncoder.MOVE_MESSAGE,
            duration, mask, SchemaValue.Group(segments));
        if (message.IsSuccess && message.Value!.Bytes.Length > CommandTiming.MAX_QUEUED_MESSAGE_LENGTH)
            return null;
        return message;
    }

    /// <summary>
    /// The most segments one <c>MOVE</c> holds, from the schema.
    /// </summary>
    private static int MaxSegments =>
        CommunicationSchema.FindMessage(TrajectoryEncoder.MOVE_MESSAGE).Value!.Items.OfType<RepeatDefinition>().First().Max;

    /// <summary>
    /// A board stepper's raw motion (its recent samples, held constant before the first and after the last) and where
    /// its last slice left it.
    /// </summary>
    /// <param name="stepper">The stepper.</param>
    /// <param name="kernel">How its motion is filtered.</param>
    private sealed class Track(StepperInfo stepper, Kernel kernel)
    {
        /// <summary>
        /// The smoother over the current samples, built when first needed after they change.
        /// </summary>
        private Smoother? smoother;

        /// <summary>
        /// The stepper.
        /// </summary>
        public StepperInfo Stepper { get; } = stepper;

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
