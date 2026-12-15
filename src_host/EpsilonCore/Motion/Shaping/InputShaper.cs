using UnitsNet;

namespace EpsilonCore.Motion.Shaping;

/// <summary>
/// The kinds of <see cref="InputShaper"/>, as in Klipper: more impulses cancel ringing over a wider band of
/// frequencies, at the cost of a longer (smoother, less sharp) shaper.
/// </summary>
public enum InputShaperType
{
    /// <summary>Zero vibration: 2 impulses over half a period. The shortest, and the most sensitive to a wrong frequency.</summary>
    ZV,

    /// <summary>Modified zero vibration: 3 impulses over ¾ of a period.</summary>
    MZV,

    /// <summary>Zero vibration and derivative: 3 impulses over a period.</summary>
    ZVD,

    /// <summary>Extra insensitive: 3 impulses over a period, with 5 % vibration allowed.</summary>
    EI,

    /// <summary>Two-hump extra insensitive: 4 impulses over 1.5 periods.</summary>
    TwoHumpEI,

    /// <summary>Three-hump extra insensitive: 5 impulses over 2 periods.</summary>
    ThreeHumpEI,
}

/// <summary>
/// An input shaper for one actuator: its planned motion is replaced by a weighted sum of copies of itself, delayed by
/// fractions of the resonance's period, so the ringing each copy excites cancels out. Set per actuator with
/// <see cref="Commands.SetupCommands.SetInputShaperCommand"/> and applied by <see cref="Planning.TrajectoryEncoder"/>,
/// which centers it so a shaped actuator still follows the plan as late as the others.
/// </summary>
/// <param name="Type">The kind of shaper.</param>
/// <param name="Frequency">The resonance it cancels: positive, at most <see cref="MaxFrequency"/>.</param>
/// <param name="DampingRatio">The resonance's damping ratio, from 0 to below 1 (usually about 0.1).</param>
public sealed record InputShaper(InputShaperType Type, Frequency Frequency, double DampingRatio = InputShaper.DEFAULT_DAMPING_RATIO)
{
    /// <summary>
    /// <see cref="DampingRatio"/> when it isn't given.
    /// </summary>
    public const double DEFAULT_DAMPING_RATIO = 0.1;

    /// <summary>
    /// The vibration the extra-insensitive shapers allow at their frequency: 5 %.
    /// </summary>
    private const double VIBRATION_TOLERANCE = 0.05;

    /// <summary>
    /// The highest <see cref="Frequency"/> accepted: 500 Hz.
    /// </summary>
    public static readonly Frequency MaxFrequency = Frequency.FromHertz(500);

    /// <summary>
    /// How long the shaper spreads a change over: its last impulse's delay.
    /// </summary>
    public Duration Duration => Duration.FromSeconds(Impulses().Times[^1]);

    /// <summary>
    /// The shaper's impulses (Klipper's definitions).
    /// </summary>
    /// <returns>Each impulse's weight (adding up to 1) and delay in seconds (the first is 0), in order.</returns>
    public (double[] Weights, double[] Times) Impulses()
    {
        double damping = DampingRatio;
        double root = Math.Sqrt(1 - (damping * damping));
        double k = Math.Exp(-damping * Math.PI / root);
        double period = 1 / (Frequency.Hertz * root);
        double v = VIBRATION_TOLERANCE;

        (double[] weights, double[] times) = Type switch
        {
            InputShaperType.ZV => ([1, k], [0, 0.5 * period]),
            InputShaperType.MZV => MZV(damping, root, period),
            InputShaperType.ZVD => ([1, 2 * k, k * k], [0, 0.5 * period, period]),
            InputShaperType.EI => ([0.25 * (1 + v), 0.5 * (1 - v) * k, 0.25 * (1 + v) * k * k], [0, 0.5 * period, period]),
            InputShaperType.TwoHumpEI => TwoHumpEI(k, period, v),
            InputShaperType.ThreeHumpEI => ThreeHumpEI(k, period, v),
            _ => throw new ArgumentOutOfRangeException(nameof(Type), Type, "Unknown input shaper type."),
        };

        double sum = weights.Sum();
        return ([.. weights.Select(weight => weight / sum)], times);
    }

    /// <summary>
    /// The modified zero vibration shaper's impulses.
    /// </summary>
    /// <param name="damping">The damping ratio.</param>
    /// <param name="root">The square root of 1 minus the damping ratio squared.</param>
    /// <param name="period">The damped period in seconds.</param>
    /// <returns>The weights (not normalized) and delays.</returns>
    private static (double[] Weights, double[] Times) MZV(double damping, double root, double period)
    {
        double k = Math.Exp(-0.75 * damping * Math.PI / root);
        double a1 = 1 - (1 / Math.Sqrt(2));
        double a2 = (Math.Sqrt(2) - 1) * k;
        double a3 = a1 * k * k;
        return ([a1, a2, a3], [0, 0.375 * period, 0.75 * period]);
    }

    /// <summary>
    /// The two-hump extra-insensitive shaper's impulses.
    /// </summary>
    /// <param name="k">The decay over half a period.</param>
    /// <param name="period">The damped period in seconds.</param>
    /// <param name="v">The vibration tolerance.</param>
    /// <returns>The weights (not normalized) and delays.</returns>
    private static (double[] Weights, double[] Times) TwoHumpEI(double k, double period, double v)
    {
        double v2 = v * v;
        double x = Math.Pow(v2 * (Math.Sqrt(1 - v2) + 1), 1.0 / 3);
        double a1 = ((3 * x * x) + (2 * x) + (3 * v2)) / (16 * x);
        double a2 = (0.5 - a1) * k;
        double a3 = a2 * k;
        double a4 = a1 * k * k * k;
        return ([a1, a2, a3, a4], [0, 0.5 * period, period, 1.5 * period]);
    }

    /// <summary>
    /// The three-hump extra-insensitive shaper's impulses.
    /// </summary>
    /// <param name="k">The decay over half a period.</param>
    /// <param name="period">The damped period in seconds.</param>
    /// <param name="v">The vibration tolerance.</param>
    /// <returns>The weights (not normalized) and delays.</returns>
    private static (double[] Weights, double[] Times) ThreeHumpEI(double k, double period, double v)
    {
        double k2 = k * k;
        double a1 = 0.0625 * (1 + (3 * v) + (2 * Math.Sqrt(2 * (v + 1) * v)));
        double a2 = 0.25 * (1 - v) * k;
        double a3 = ((0.5 * (1 + v)) - (2 * a1)) * k2;
        double a4 = a2 * k2;
        double a5 = a1 * k2 * k2;
        return ([a1, a2, a3, a4, a5], [0, 0.5 * period, period, 1.5 * period, 2 * period]);
    }
}
