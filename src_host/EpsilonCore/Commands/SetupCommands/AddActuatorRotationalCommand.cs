using EpsilonCore.Actuator;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Communication;
using EpsilonCore.Machines;

using UnitsNet;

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
        IReadOnlyList<BoardMessage> setupMessages = [];
        string? setupWarning = null;
        Duration setupDuration = Duration.Zero;
        if (actuatorToAdd is IStepper stepper)
        {
            Result<StepperSetupResult> configured = StepperSetup.Configure(initialMachine, stepper);
            if (configured.IsError)
                return QueuedCommand.Error(this, configured.Exception!.Message);
            actuatorToAdd = (IActuatorRotational)configured.Value!.Stepper;
            setupMessages = configured.Value.Messages;
            setupWarning = configured.Value.Warning;
            setupDuration = configured.Value.ExpectedDuration;
        }

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                ActuatorsRotational = initialMachine.Entities.ActuatorsRotational.Add(actuatorToAdd.Id, actuatorToAdd)
            }
        };

        // Sets the stepper up on its board, if a board drives it.
        IEnumerable<Result<BoardMessage>> messages = setupMessages.Select(message => (Result<BoardMessage>)message);

        if (initialMachine.Entities.ActuatorsRotational.ContainsEntityWithName(actuatorToAdd.Name))
            return QueuedCommand.Warning(this,
                $"A rotational actuator with the same name'{Actuator.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine).WithMessages(messages) with { ExpectedDuration = setupDuration };

        if (setupWarning is not null)
            return QueuedCommand.Warning(this, setupWarning, initialMachine, resultantMachine).WithMessages(messages) with { ExpectedDuration = setupDuration };

        return QueuedCommand.Success(this, initialMachine, resultantMachine).WithMessages(messages) with { ExpectedDuration = setupDuration };
    }
}

