namespace EpsilonCore.Actuator;

/// <summary>
/// A stepper's limits in microsteps, as its board needs them to stop it and to babystep it.
/// </summary>
/// <param name="MaxSpeed">Its maximum speed, in microsteps per second.</param>
/// <param name="MaxSquareCornerSpeed">Its max square corner speed, in microsteps per second.</param>
/// <param name="InstantStopSpeed">The fastest it can stop at once without losing steps, in microsteps per second.</param>
/// <param name="StopTailDeceleration">How hard it may slow down in a stop tail, in microsteps per second squared.</param>
/// <param name="BabystepSpeed">The fastest babysteps go, in microsteps per second.</param>
/// <param name="BabystepAcceleration">How hard babysteps speed it up and slow it down, in microsteps per second
/// squared.</param>
public readonly record struct StepperLimits(
    double MaxSpeed,
    double MaxSquareCornerSpeed,
    double InstantStopSpeed,
    double StopTailDeceleration,
    double BabystepAcceleration,
    double BabystepSpeed)
{
    /// <summary>
    /// How long its stop tail takes from its maximum speed: the machine's stop tail is the longest of these.
    /// </summary>
    public double StopTailSeconds => MaxSpeed / StopTailDeceleration;
}
