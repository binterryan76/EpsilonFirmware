using EpsilonCore.Boards;

namespace EpsilonCore.Actuator;

/// <summary>
/// The pins of a step/direction stepper driver (such as a TMC2209 in standalone mode), which a board drives to move an
/// <see cref="IStepper"/>. The pins must be digital outputs on the stepper's board, added with
/// <see cref="Commands.SetupCommands.AddPinCommand"/> first; adding the stepper replaces them with the added pins.
/// </summary>
/// <param name="Step">The step pin: each rising edge is one microstep.</param>
/// <param name="Direction">The direction pin.</param>
/// <param name="Enable">The enable pin, or null if the driver is always enabled.</param>
/// <param name="InvertDirection">True if a positive move drives <paramref name="Direction"/> low.</param>
/// <param name="EnableHigh">True if a high <paramref name="Enable"/> enables the driver (most drivers are enabled by
/// a low one).</param>
public sealed record StepperDriver(
    Pin Step,
    Pin Direction,
    Pin? Enable = null,
    bool InvertDirection = false,
    bool EnableHigh = false);
