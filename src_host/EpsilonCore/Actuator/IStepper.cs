using EpsilonMotion;

namespace EpsilonCore.Actuator;

/// <summary>
/// An actuator driven by a stepper motor: moves are sent to its board as curves in microsteps (see
/// <see cref="EpsilonMotion.CurveFitter"/>), and the board makes the steps.
/// </summary>
public interface IStepper : IActuator
{
    /// <summary>
    /// The id of its <see cref="StepperDriver"/> in <see cref="Machines.Entities.StepperDrivers"/>, added first with
    /// <see cref="Commands.SetupCommands.AddStepperDriverCommand"/>; or null if no board drives it (moves then send
    /// nothing for it, which is only useful for planning without hardware). A driver drives one stepper.
    /// </summary>
    public uint? DriverId { get; }

    /// <summary>
    /// Which of its board's steppers it is (0 to 7), assigned when it is added with a <see cref="DriverId"/>; null
    /// otherwise.
    /// </summary>
    public byte? BoardStepper { get; }

    /// <summary>
    /// Microsteps per full step: the driver's microstepping, which a <see cref="Tmc2209"/> is set to. It belongs to
    /// the stepper, not the driver, because the stepper's motion is counted in microsteps.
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
    /// Returns a copy with another board stepper, because an interface can't use <c>with</c>.
    /// </summary>
    /// <param name="boardStepper">Which of its board's steppers it is.</param>
    /// <returns>The copy.</returns>
    public IStepper WithBoardStepper(byte? boardStepper);
}
