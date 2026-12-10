using EpsilonCore.Actuator;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Communication;
using EpsilonCore.Machines;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Command to add an <see cref="IActuatorLinear"/> to a <see cref="MachineStatePredicted"/>. A stepper with a
/// <see cref="IStepper.Driver"/> is set up on its board (<c>CONFIG_STEPPER</c>); see <see cref="StepperSetup"/>.
/// </summary>
/// <param name="Actuator"></param>
/// <param name="LineNumber"></param>
public record AddActuatorLinearCommand(IActuatorLinear Actuator, uint? LineNumber = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add linear actuator '{Actuator.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        IActuatorLinear actuatorToAdd = Actuator.With(id: initialMachine.Entities.ActuatorsLinear.NextId());
        BoardMessage? configureMessage = null;
        if (actuatorToAdd is IStepper stepper)
        {
            Result<(IStepper Stepper, BoardMessage? Message)> configured = StepperSetup.Configure(initialMachine, stepper);
            if (configured.IsError)
                return QueuedCommand.Error(this, configured.Exception!.Message);
            actuatorToAdd = (IActuatorLinear)configured.Value.Stepper;
            configureMessage = configured.Value.Message;
        }

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                ActuatorsLinear = initialMachine.Entities.ActuatorsLinear.Add(actuatorToAdd.Id, actuatorToAdd)
            }
        };

        // Sets the stepper up on its board, if a board drives it.
        IEnumerable<Result<BoardMessage>> messages = configureMessage is null ? [] : [configureMessage];

        if (initialMachine.Entities.ActuatorsLinear.ContainsEntityWithName(actuatorToAdd.Name))
            return QueuedCommand.Warning(this,
                $"A linear actuator with the same name'{Actuator.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine).WithMessages(messages);

        return QueuedCommand.Success(this, initialMachine, resultantMachine).WithMessages(messages);
    }
}
