using EpsilonCore.Actuator;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;

using EpsilonProtocol;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Command to add an <see cref="IActuatorRotational"/> to a <see cref="MachineStatePredicted"/>. A stepper with a
/// <see cref="IStepper.Driver"/> is set up on its board (<c>CONFIG_STEPPER</c>); see <see cref="StepperSetup"/>.
/// </summary>
/// <param name="Actuator"></param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddActuatorRotationalCommand(IActuatorRotational Actuator, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add rotational actuator '{Actuator.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!(Actuator.QualitySpeed > RotationalSpeed.Zero) || Actuator.QualitySpeed > Actuator.MaxSpeed)
            return QueuedCommand.Error(this,
                $"The quality speed of actuator '{Actuator.Name}' must be above 0 and at most its max speed ({Actuator.MaxSpeed})");
        if (!(Actuator.QualitySquareCornerSpeed > RotationalSpeed.Zero) || Actuator.QualitySquareCornerSpeed > Actuator.MaxSquareCornerSpeed)
            return QueuedCommand.Error(this,
                $"The quality square corner speed of actuator '{Actuator.Name}' must be above 0 and at most its max square corner speed ({Actuator.MaxSquareCornerSpeed})");
        if (!(Actuator.QualityAcceleration > RotationalAcceleration.Zero) || Actuator.QualityAcceleration > Actuator.MaxAcceleration)
            return QueuedCommand.Error(this,
                $"The quality acceleration of actuator '{Actuator.Name}' must be above 0 and at most its max acceleration ({Actuator.MaxAcceleration})");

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

