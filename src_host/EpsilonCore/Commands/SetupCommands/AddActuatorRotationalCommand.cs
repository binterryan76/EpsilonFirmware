using EpsilonCore.Actuator;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Communication;
using EpsilonCore.Machines;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Command to add an <see cref="IActuatorRotational"/> to a <see cref="MachineStatePredicted"/>. A stepper with a
/// <see cref="IStepper.Driver"/> is set up on its board (<c>CONFIG_STEPPER</c>); see <see cref="StepperSetup"/>.
/// </summary>
/// <param name="Actuator"></param>
/// <param name="LineNumber"></param>
public record AddActuatorRotationalCommand(IActuatorRotational Actuator, uint? LineNumber = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add rotational actuator '{Actuator.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        IActuatorRotational actuatorToAdd = Actuator.With(id: initialMachine.Entities.ActuatorsRotational.NextId());
        BoardMessage? configureMessage = null;
        if (actuatorToAdd is IStepper stepper)
        {
            Result<(IStepper Stepper, BoardMessage? Message)> configured = StepperSetup.Configure(initialMachine, stepper);
            if (configured.IsError)
                return QueuedCommand.Error(this, configured.Exception!.Message);
            actuatorToAdd = (IActuatorRotational)configured.Value.Stepper;
            configureMessage = configured.Value.Message;
        }

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                ActuatorsRotational = initialMachine.Entities.ActuatorsRotational.Add(actuatorToAdd.Id, actuatorToAdd)
            }
        };

        // Sets the stepper up on its board, if a board drives it.
        IEnumerable<Result<BoardMessage>> messages = configureMessage is null ? [] : [configureMessage];

        if (initialMachine.Entities.ActuatorsRotational.ContainsEntityWithName(actuatorToAdd.Name))
            return QueuedCommand.Warning(this,
                $"A rotational actuator with the same name'{Actuator.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine).WithMessages(messages);

        return QueuedCommand.Success(this, initialMachine, resultantMachine).WithMessages(messages);
    }
}

