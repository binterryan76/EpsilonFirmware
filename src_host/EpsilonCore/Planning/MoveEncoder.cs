using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Commands;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using EpsilonCore.Motion;
using GenericHelpers;

namespace EpsilonCore.Planning;

/// <summary>
/// Turns a solved <see cref="Move"/> into the <c>MOVE</c> messages for the boards that drive its steppers: samples
/// each stepper's planned motion in substeps, fits curves to it with <see cref="CurveFitter"/>, and splits each board's
/// curves into as few messages as fit (sent back to back). A move starts and ends on whole microsteps: the rounding of
/// its two ends is spread linearly along the move, so a stepper's position on the board is always the rounded
/// position of where the planner put it. Pure and thread safe.
/// </summary>
public static class MoveEncoder
{
    /// <summary>
    /// One stepper's motion during the move.
    /// </summary>
    /// <param name="Stepper">The stepper.</param>
    /// <param name="Samples">Its motion at each of the move's points.</param>
    /// <param name="Ticks">Each sample's knot tick.</param>
    /// <param name="Positions">Each sample's knot position.</param>
    /// <param name="Velocities">Each sample's knot velocity.</param>
    private sealed record StepperMotion(IStepper Stepper, CurveSample[] Samples, ulong[] Ticks, long[] Positions, long[] Velocities);

    /// <summary>
    /// Builds the move's messages.
    /// </summary>
    /// <param name="move">The move, solved (its points have times).</param>
    /// <param name="machine">The machine the move starts from, for its boards.</param>
    /// <returns>The messages, each board's in order; empty if no board drives the move's steppers. An error if a
    /// stepper's board is missing.</returns>
    public static Result<IReadOnlyList<BoardMessage>> Encode(Move move, MachineStatePredicted machine)
    {
        List<BoardMessage> messages = [];
        if (move.Points.Count < 2)
            return messages;

        foreach (IGrouping<int, (IStepper Stepper, int Index, bool IsLinear)> boardSteppers in Steppers(move).GroupBy(entry => entry.Stepper.BoardId))
        {
            if (boardSteppers.Key < 0 || !machine.Entities.Boards.TryGetValue((uint)boardSteppers.Key, out Board? board))
                return new ArgumentException($"Board {boardSteppers.Key} of stepper '{boardSteppers.First().Stepper.Name}' doesn't exist in machine '{machine.Name}'.");

            double ticksPerSecond = board.ClockFrequency.Hertz;
            List<StepperMotion> motions = [];
            foreach ((IStepper stepper, int index, bool isLinear) in boardSteppers.OrderBy(entry => entry.Stepper.BoardStepper))
            {
                CurveSample[] samples = Sample(move, stepper, index, isLinear);
                if (IsStill(samples, stepper.FitTolerance * CurveFitter.SUBSTEPS_PER_MICROSTEP))
                    continue;
                (ulong[] ticks, long[] positions, long[] velocities) = CurveFitter.Knots(samples, ticksPerSecond);
                motions.Add(new StepperMotion(stepper, samples, ticks, positions, velocities));
            }

            if (motions.Count <= 0)
                continue;

            Result<List<BoardMessage>> boardMessages = EncodeBoard(board, motions, ticksPerSecond);
            if (boardMessages.IsError)
                return boardMessages.Exception!;
            messages.AddRange(boardMessages.Value!);
        }

        return messages;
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
    /// Samples a stepper's motion at every point of the move, in substeps from the move's start, with the rounding of
    /// both ends spread linearly along the path so it starts at 0 and ends on a whole microstep.
    /// </summary>
    /// <param name="move">The solved move.</param>
    /// <param name="stepper">The stepper.</param>
    /// <param name="index">Its index among the move's linear or rotational actuators.</param>
    /// <param name="isLinear">True for a linear actuator.</param>
    /// <returns>One sample per point.</returns>
    private static CurveSample[] Sample(Move move, IStepper stepper, int index, bool isLinear)
    {
        int count = move.Points.Count;
        double[] microsteps = new double[count];
        double[] derivatives = new double[count];
        for (int i = 0; i < count; i++)
        {
            MovePoint point = move.Points[i];
            double position = isLinear
                ? point.ActuatorPositionsLinear[index]?.Meters ?? 0
                : point.ActuatorPositionsRotational[index]?.Radians ?? 0;
            double derivative = isLinear
                ? point.ActuatorPositionDerivatives1Linear[index]?.Meters ?? 0
                : point.ActuatorPositionDerivatives1Rotational[index]?.Radians ?? 0;
            microsteps[i] = position * stepper.MicrostepsPerUnit;
            derivatives[i] = derivative * stepper.MicrostepsPerUnit;
        }

        double startOffset = Math.Round(microsteps[0]) - microsteps[0];
        double endOffset = Math.Round(microsteps[^1]) - microsteps[^1];
        double origin = Math.Round(microsteps[0]);
        CurveSample[] samples = new CurveSample[count];
        for (int i = 0; i < count; i++)
        {
            MovePoint point = move.Points[i];
            double ratio = point.PathRatio;
            double dsDt = point.ActualDsDt.Hertz;
            double position = microsteps[i] + (startOffset * (1 - ratio)) + (endOffset * ratio) - origin;
            double velocity = (derivatives[i] + endOffset - startOffset) * dsDt;
            samples[i] = new CurveSample(point.Time.Seconds, position * CurveFitter.SUBSTEPS_PER_MICROSTEP,
                velocity * CurveFitter.SUBSTEPS_PER_MICROSTEP);
        }

        // Moves start and end at rest.
        samples[0] = samples[0] with { Position = 0, Velocity = 0 };
        samples[^1] = samples[^1] with { Velocity = 0 };
        return samples;
    }

    /// <summary>
    /// Checks whether a stepper stays put during the move: it ends where it started and never strays further than
    /// the tolerance.
    /// </summary>
    /// <param name="samples">Its samples.</param>
    /// <param name="tolerance">The tolerance in substeps.</param>
    /// <returns>True if it needs no curve.</returns>
    private static bool IsStill(CurveSample[] samples, double tolerance) =>
        Math.Round(samples[^1].Position) == 0 && samples.All(sample => Math.Abs(sample.Position) <= tolerance);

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
}
