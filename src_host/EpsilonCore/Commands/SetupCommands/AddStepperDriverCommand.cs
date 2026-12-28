using EpsilonCore.Actuator;
using EpsilonCore.Machines;
using GenericHelpers;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a <see cref="StepperDriver"/> to a machine under its id, before the stepper that uses it
/// (<see cref="IStepper.DriverId"/>). Its pins must have been added, all on one board (see
/// <see cref="StepperSetup.ResolveDriver"/>). Sends nothing: the board sets a driver up with its stepper.
/// </summary>
/// <param name="Driver">The driver.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddStepperDriverCommand(StepperDriver Driver, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Add stepper driver {Driver.Id} '{Driver.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Driver.Value is null)
            return QueuedCommand.Error(this, "The driver is empty");
        Entities entities = initialMachine.Entities;
        if (entities.StepperDrivers.ContainsKey(Driver.Id))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' already has a stepper driver {Driver.Id}");

        Result<StepperDriver> resolved = StepperSetup.ResolveDriver(initialMachine, Driver);
        if (resolved.IsError)
            return QueuedCommand.Error(this, resolved.Exception.Message);
        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = entities with { StepperDrivers = entities.StepperDrivers.Add(Driver.Id, resolved.Value) },
        };

        if (entities.StepperDrivers.Values.Any(other => other.Name == Driver.Name))
            return QueuedCommand.Warning(this,
                $"A stepper driver with the same name '{Driver.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine, resultantMachine);
        return QueuedCommand.Success(this, initialMachine, resultantMachine);
    }
}

/// <summary>
/// Changes the settings of a <see cref="Tmc2209Driver"/> (current, chopper mode, interpolation, even its UART), so a
/// rebuild or reattach reproduces them: raw register writes would be lost. If a stepper uses the driver, its UART
/// setup and register writes are sent again (<see cref="StepperSetup.TmcMessages"/>), with the machine at rest.
/// </summary>
/// <param name="DriverId">The driver's id.</param>
/// <param name="Settings">The new settings.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record ConfigureStepperDriverCommand(uint DriverId, Tmc2209 Settings, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description => $"Configure stepper driver {DriverId}";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        Entities entities = initialMachine.Entities;
        if (!entities.StepperDrivers.TryGetValue(DriverId, out StepperDriver driver))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' has no stepper driver {DriverId}");
        if (driver.Value is not Tmc2209Driver tmc)
            return QueuedCommand.Error(this, $"Driver '{driver.Name}' isn't a TMC2209, so it has no settings to change");
        if (tmc.Settings == Settings)
            return QueuedCommand.Unnecessary(this, $"Driver '{driver.Name}' already has these settings");

        Result<StepperDriver> resolved = StepperSetup.ResolveDriver(initialMachine, tmc with { Settings = Settings });
        if (resolved.IsError)
            return QueuedCommand.Error(this, resolved.Exception.Message);
        Entities changed = entities with { StepperDrivers = entities.StepperDrivers.SetItem(DriverId, resolved.Value) };

        IStepper? stepper = StepperSetup.DrivenSteppers(changed).FirstOrDefault(driven => driven.DriverId == DriverId);
        if (stepper is not null && Settings.Registers(stepper.MicrostepsPerFullStep) is { IsError: true } registers)
            return QueuedCommand.Error(this, $"Stepper '{stepper.Name}': {registers.Exception.Message}");
        MachineStatePredicted resultantMachine = initialMachine with { Entities = changed };
        if (stepper is null)
            return QueuedCommand.Success(this, initialMachine, resultantMachine);

        Result<EpsilonProtocol.BoardMessage[]> messages = StepperSetup.TmcMessages(changed, stepper);
        if (messages.IsError)
            return QueuedCommand.Error(this, messages.Exception.Message);
        QueuedCommand result = QueuedCommand.Success(this, initialMachine, resultantMachine) with
        {
            ExpectedDuration = StepperSetup.ExpectedDuration(changed, stepper),
        };
        return result.WithMessages(messages.Value!.Select(message => (Result<EpsilonProtocol.BoardMessage>)message));
    }
}
