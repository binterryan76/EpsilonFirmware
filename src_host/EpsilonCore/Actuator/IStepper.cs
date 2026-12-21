using EpsilonMotion;

namespace EpsilonCore.Actuator;

/// <summary>
/// An actuator driven by a stepper motor: moves are sent to its board as curves in microsteps (see
/// <see cref="EpsilonMotion.CurveFitter"/>), and the board makes the steps.
/// </summary>
public interface IStepper : IActuator
{
    /// <summary>
    /// The pins of its driver, or null if no board drives it (moves then send nothing for it, which is only useful
    /// for planning without hardware).
    /// </summary>
    public StepperDriver? Driver { get; }

    /// <summary>
    /// Which of its board's steppers it is (0 to 7), assigned when it is added with a <see cref="Driver"/>; null
    /// otherwise.
    /// </summary>
    public byte? BoardStepper { get; }

    /// <summary>
    /// Microsteps per full step: the driver's microstepping, which a <see cref="Tmc2209"/> is set to.
    /// </summary>
    public int MicrostepsPerFullStep { get; }

    /// <summary>
    /// Microsteps per actuator unit: per metre for a linear actuator, per radian for a rotational one.
    /// </summary>
    public double MicrostepsPerUnit { get; }

    /// <summary>
    /// How far, in microsteps, the curves sent to the board may stray from the planned motion.
    /// </summary>
    public double FitTolerance { get; }

    /// <summary>
    /// Its limits in microsteps, for its board: how fast it may stop at once, how hard it slows in a stop tail and
    /// how babysteps move it.
    /// </summary>
    public StepperLimits Limits { get; }

    /// <summary>
    /// Returns a copy with another driver and board stepper, because an interface can't use <c>with</c>.
    /// </summary>
    /// <param name="driver">The driver, with its pins as added to the machine.</param>
    /// <param name="boardStepper">Which of its board's steppers it is.</param>
    /// <returns>The copy.</returns>
    public IStepper WithDriver(StepperDriver? driver, byte? boardStepper);
}
