using EpsilonCore.Boards;
using EpsilonCore.Machines;

namespace EpsilonCore.Actuator;

/// <summary>
/// What every stepper driver has: the pins a board drives it with, all on one board. The pins must be digital outputs
/// added with <see cref="Commands.SetupCommands.AddPinCommand"/> first; adding the driver replaces them with the added
/// pins.
/// </summary>
public interface IStepperDriver : IEntity
{
    /// <summary>
    /// The step pin: each rising edge is one microstep.
    /// </summary>
    public Pin Step { get; }

    /// <summary>
    /// The direction pin.
    /// </summary>
    public Pin Direction { get; }

    /// <summary>
    /// The enable pin, or null if the driver is always enabled.
    /// </summary>
    public Pin? Enable { get; }

    /// <summary>
    /// True if a positive move drives <see cref="Direction"/> low.
    /// </summary>
    public bool InvertDirection { get; }

    /// <summary>
    /// True if a high <see cref="Enable"/> enables the driver (most drivers are enabled by a low one).
    /// </summary>
    public bool EnableHigh { get; }
}

/// <summary>
/// A step/direction driver in standalone mode: its microstepping and current are set by its pins or a potentiometer.
/// </summary>
/// <param name="Id">The driver's id, chosen by the script and unique among the machine's drivers; steppers refer to it
/// by it (<see cref="IStepper.DriverId"/>).</param>
/// <param name="Name">Name used in messages about the driver.</param>
/// <param name="Step"><inheritdoc cref="IStepperDriver.Step" path="/summary"/></param>
/// <param name="Direction"><inheritdoc cref="IStepperDriver.Direction" path="/summary"/></param>
/// <param name="Enable"><inheritdoc cref="IStepperDriver.Enable" path="/summary"/></param>
/// <param name="InvertDirection"><inheritdoc cref="IStepperDriver.InvertDirection" path="/summary"/></param>
/// <param name="EnableHigh"><inheritdoc cref="IStepperDriver.EnableHigh" path="/summary"/></param>
public sealed record StepDirDriver(
    uint Id,
    string Name,
    Pin Step,
    Pin Direction,
    Pin? Enable = null,
    bool InvertDirection = false,
    bool EnableHigh = false) : IStepperDriver;

/// <summary>
/// A TMC2209 set up over its UART: it stores the driver's <see cref="Tmc2209"/> settings (current, chopper mode and so
/// on), not registers, which are worked out from them and the stepper's microstepping whenever they are sent, so a
/// rebuild or reattach reproduces them. Changed with <see cref="Commands.SetupCommands.ConfigureStepperDriverCommand"/>.
/// </summary>
/// <param name="Id"><inheritdoc cref="StepDirDriver" path="/param[@name='Id']"/></param>
/// <param name="Name">Name used in messages about the driver.</param>
/// <param name="Step"><inheritdoc cref="IStepperDriver.Step" path="/summary"/></param>
/// <param name="Direction"><inheritdoc cref="IStepperDriver.Direction" path="/summary"/></param>
/// <param name="Settings">Its UART and settings.</param>
/// <param name="Enable"><inheritdoc cref="IStepperDriver.Enable" path="/summary"/></param>
/// <param name="InvertDirection"><inheritdoc cref="IStepperDriver.InvertDirection" path="/summary"/></param>
/// <param name="EnableHigh"><inheritdoc cref="IStepperDriver.EnableHigh" path="/summary"/></param>
public sealed record Tmc2209Driver(
    uint Id,
    string Name,
    Pin Step,
    Pin Direction,
    Tmc2209 Settings,
    Pin? Enable = null,
    bool InvertDirection = false,
    bool EnableHigh = false) : IStepperDriver;

/// <summary>
/// A stepper driver: one of <see cref="StepDirDriver"/> and <see cref="Tmc2209Driver"/>, so a <c>switch</c> on it is
/// checked for missing cases. Drivers are entities in <see cref="Entities.StepperDrivers"/> by their id, added with
/// <see cref="Commands.SetupCommands.AddStepperDriverCommand"/> before the stepper that uses them
/// (<see cref="IStepper.DriverId"/>); they send nothing of their own, since the board sets a driver up with its stepper.
/// </summary>
public union StepperDriver(StepDirDriver, Tmc2209Driver)
{
    /// <summary>
    /// The driver as its common members.
    /// </summary>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>, so it holds no record.</exception>
    public IStepperDriver Driver => Value as IStepperDriver
        ?? throw new InvalidOperationException($"This {nameof(StepperDriver)} holds no driver");

    /// <inheritdoc cref="IEntity.Id"/>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>.</exception>
    public uint Id => Driver.Id;

    /// <inheritdoc cref="IEntity.Name"/>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>.</exception>
    public string Name => Driver.Name;

    /// <inheritdoc cref="IStepperDriver.Step"/>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>.</exception>
    public Pin Step => Driver.Step;

    /// <inheritdoc cref="IStepperDriver.Direction"/>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>.</exception>
    public Pin Direction => Driver.Direction;

    /// <inheritdoc cref="IStepperDriver.Enable"/>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>.</exception>
    public Pin? Enable => Driver.Enable;

    /// <inheritdoc cref="IStepperDriver.InvertDirection"/>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>.</exception>
    public bool InvertDirection => Driver.InvertDirection;

    /// <inheritdoc cref="IStepperDriver.EnableHigh"/>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>.</exception>
    public bool EnableHigh => Driver.EnableHigh;

    /// <summary>
    /// The board the driver is on: its step pin's.
    /// </summary>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>.</exception>
    public uint BoardId => Step.BoardId;

    /// <summary>
    /// The TMC2209 settings of a <see cref="Tmc2209Driver"/>, or null for a <see cref="StepDirDriver"/>.
    /// </summary>
    /// <exception cref="System.Runtime.CompilerServices.SwitchExpressionException">The driver is <c>default</c>.</exception>
    public Tmc2209? Tmc => this switch
    {
        StepDirDriver => null,
        Tmc2209Driver tmc => tmc.Settings,
    };

    /// <summary>
    /// Returns the same driver on other pins (and, for a TMC2209, other UART pins), keeping everything else.
    /// </summary>
    /// <param name="step">The step pin.</param>
    /// <param name="direction">The direction pin.</param>
    /// <param name="enable">The enable pin, or null.</param>
    /// <param name="tmc">For a <see cref="Tmc2209Driver"/>, its settings; ignored otherwise.</param>
    /// <returns>The driver.</returns>
    /// <exception cref="System.Runtime.CompilerServices.SwitchExpressionException">The driver is <c>default</c>.</exception>
    public StepperDriver WithPins(Pin step, Pin direction, Pin? enable, Tmc2209? tmc) => this switch
    {
        StepDirDriver plain => plain with { Step = step, Direction = direction, Enable = enable },
        Tmc2209Driver uart => uart with { Step = step, Direction = direction, Enable = enable, Settings = tmc ?? uart.Settings },
    };

    /// <summary>
    /// Returns the command that would add this driver again as it is configured. For exporting a machine as a setup
    /// script.
    /// </summary>
    /// <returns>The command.</returns>
    /// <exception cref="InvalidOperationException">The driver is <c>default</c>.</exception>
    public Commands.SetupCommands.AddStepperDriverCommand ToSetupCommand() => Value is null
        ? throw new InvalidOperationException($"This {nameof(StepperDriver)} holds no driver")
        : new(this);
}
