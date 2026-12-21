using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonMotion;

/// <summary>
/// The machine settings the <see cref="TrajectoryEncoder{TItem, TState}"/> needs: how motion is smoothed and shaped,
/// and each board's clock. The encoder reads them from its states through the function it is created with, so a
/// change (a new smooth time, pressure advance window or input shaper) takes effect with the item that makes it.
/// </summary>
/// <param name="SmoothTime">The window every stepper's motion is smoothed over (EpsilonCore's
/// <c>MotionSystem.SmoothTime</c>). Positive.</param>
/// <param name="ExtruderSmoothTimes">Every extruder's pressure advance smooth time, whether or not a board drives its
/// stepper: each one is a filter the motion may need to settle after.</param>
/// <param name="InputShapers">Every actuator's input shaper, for the same reason.</param>
/// <param name="BoardClocks">Each board's clock rate, by communicator id.</param>
public sealed record MotionConfig(
    Duration SmoothTime,
    ImmutableArray<Duration> ExtruderSmoothTimes,
    ImmutableArray<InputShaper> InputShapers,
    ImmutableDictionary<uint, Frequency> BoardClocks)
{
    /// <summary>
    /// How much longer than planned a run of moves from rest to rest takes in the stream: the motion settles
    /// <see cref="SettleAfter"/> after the plan stops, and starts the <see cref="Lookahead"/> late. Previews add it to
    /// the last move before rest.
    /// </summary>
    public Duration RestTime => Duration.FromSeconds(SettleAfter + Lookahead);

    /// <summary>
    /// How much of the raw motion ahead of a time the smoothed motion at that time depends on, in seconds: the largest
    /// <see cref="Kernel.Shift"/> of the <see cref="Kernels"/>, or 0.
    /// </summary>
    internal double Lookahead => Math.Max(0, Kernels.Max(kernel => kernel.Shift));

    /// <summary>
    /// How long after the raw motion stops every stepper's smoothed motion is at rest, in seconds: the largest
    /// <see cref="Kernel.SettleAfter"/> of the <see cref="Kernels"/>.
    /// </summary>
    internal double SettleAfter => Kernels.Max(kernel => kernel.SettleAfter);

    /// <summary>
    /// Every kernel a stepper can be smoothed with: the plain box window, each extruder's window and each shaper.
    /// </summary>
    internal IEnumerable<Kernel> Kernels
    {
        get
        {
            double window = SmoothTime.Seconds;
            yield return new Kernel(window, window, null);
            foreach (Duration extruderWindow in ExtruderSmoothTimes)
                yield return new Kernel(extruderWindow.Seconds, window, null);
            foreach (InputShaper shaper in InputShapers)
                yield return new Kernel(window, window, shaper);
        }
    }
}
