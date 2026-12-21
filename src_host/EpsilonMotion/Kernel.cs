namespace EpsilonMotion;

/// <summary>
/// How a stepper's raw motion becomes the motion it is sent: the input shaper's impulses (or one impulse, without a
/// shaper), each followed by a box window, with the raw samples kept <see cref="Shift"/> earlier than planned so the
/// stepper follows the plan half the machine's window late, whatever its filter.
/// </summary>
/// <param name="Window">The box window, in seconds: the machine's <see cref="MotionConfig.SmoothTime"/>, or an
/// extruder's pressure advance smooth time.</param>
/// <param name="MachineWindow">The machine's <see cref="MotionConfig.SmoothTime"/>, in seconds.</param>
/// <param name="Shaper">The actuator's input shaper, or null.</param>
internal sealed record Kernel(double Window, double MachineWindow, InputShaper? Shaper)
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
