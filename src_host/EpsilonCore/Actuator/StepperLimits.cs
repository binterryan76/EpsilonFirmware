namespace EpsilonCore.Actuator;

/// <summary>
/// A stepper's limits in microsteps, as its board needs them to stop it and to babystep it.
/// </summary>
/// <param name="MaxSpeed">Its maximum speed, in microsteps per second.</param>
/// <param name="SquareCornerSpeed">Its square corner speed, in microsteps per second; babysteps never go faster.</param>
/// <param name="InstantStopSpeed">The fastest it can stop at once without losing steps, in microsteps per second.</param>
/// <param name="StopTailDeceleration">How hard it may slow down in a stop tail, in microsteps per second squared.</param>
/// <param name="BabystepAcceleration">How hard babysteps speed it up and slow it down, in microsteps per second
/// squared.</param>
public readonly record struct StepperLimits(
    double MaxSpeed,
    double SquareCornerSpeed,
    double InstantStopSpeed,
    double StopTailDeceleration,
    double BabystepAcceleration)
{
    /// <summary>
    /// How long its stop tail takes from its maximum speed: the machine's stop tail is the longest of these.
    /// </summary>
    public double StopTailSeconds => MaxSpeed / StopTailDeceleration;
}
