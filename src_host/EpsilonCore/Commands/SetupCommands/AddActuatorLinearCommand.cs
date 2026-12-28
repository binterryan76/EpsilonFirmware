using EpsilonCore.Actuator;
using EpsilonCore.Helpers; using GenericHelpers;
using EpsilonCore.Machines;

using EpsilonProtocol;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Command to add an <see cref="IActuatorLinear"/> to a <see cref="MachineStatePredicted"/>. A stepper with a
/// <see cref="IStepper.DriverId"/> is set up on its board (<c>CONFIG_STEPPER</c>); see <see cref="StepperSetup"/>.
/// </summary>
/// <param name="Actuator"></param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddActuatorLinearCommand(IActuatorLinear Actuator, CommandSource? Source = null) : ICommand
{
    /// <inheritdoc />
    public string Description { get; } = $"Add linear actuator '{Actuator.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => true;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (!(Actuator.QualitySpeed > Speed.Zero) || Actuator.QualitySpeed > Actuator.MaxSpeed)
            return QueuedCommand.Error(this,
                $"The quality speed of actuator '{Actuator.Name}' must be above 0 and at most its max speed ({Actuator.MaxSpeed})");
        if (!(Actuator.QualitySquareCornerSpeed > Speed.Zero) || Actuator.QualitySquareCornerSpeed > Actuator.MaxSquareCornerSpeed)
            return QueuedCommand.Error(this,
                $"The quality square corner speed of actuator '{Actuator.Name}' must be above 0 and at most its max square corner speed ({Actuator.MaxSquareCornerSpeed})");
        if (!(Actuator.QualityAcceleration > Acceleration.Zero) || Actuator.QualityAcceleration > Actuator.MaxAcceleration)
            return QueuedCommand.Error(this,
                $"The quality acceleration of actuator '{Actuator.Name}' must be above 0 and at most its max acceleration ({Actuator.MaxAcceleration})");

        IActuatorLinear actuatorToAdd = Actuator.With(id: initialMachine.Entities.ActuatorsLinear.NextId());
        string? setupWarning = null;
        if (actuatorToAdd is IStepper stepper)
        {
            Result<StepperSetupResult> configured = StepperSetup.Configure(initialMachine, stepper);
            if (configured.IsError)
                return QueuedCommand.Error(this, configured.Exception!.Message);
            actuatorToAdd = (IActuatorLinear)configured.Value!.Stepper;
            setupWarning = configured.Value.Warning;
        }

        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                ActuatorsLinear = initialMachine.Entities.ActuatorsLinear.Add(actuatorToAdd.Id, actuatorToAdd)
            }
        };

        // Sets the stepper up on its board, if a board drives it, and resends every board's stop tail.
        Result<BoardMessage[]> messages = CreateMessages(resultantMachine.Entities, new ActuatorLinearKey(actuatorToAdd.Id));
        if (messages.IsError)
            return QueuedCommand.Error(this, messages.Exception!.Message);
        BoardMessage[] stopTails = [];
        if (actuatorToAdd is IStepper { BoardStepper: not null })
        {
            Result<BoardMessage[]> tails = StepperSetup.StopTailMessages(resultantMachine.Entities);
            if (tails.IsError)
                return QueuedCommand.Error(this, tails.Exception!.Message);
            stopTails = tails.Value!;
        }
        IEnumerable<Result<BoardMessage>> toSend = messages.Value!.Concat(stopTails).Select(message => (Result<BoardMessage>)message);
        Duration setupDuration = actuatorToAdd is IStepper added ? StepperSetup.ExpectedDuration(resultantMachine.Entities, added) : Duration.Zero;

        QueuedCommand result;
        if (initialMachine.Entities.ActuatorsLinear.ContainsEntityWithName(actuatorToAdd.Name))
            result = QueuedCommand.Warning(this,
                $"A linear actuator with the same name'{Actuator.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine,
                resultantMachine);
        else if (setupWarning is not null)
            result = QueuedCommand.Warning(this, setupWarning, initialMachine, resultantMachine);
        else
            result = QueuedCommand.Success(this, initialMachine, resultantMachine);
        return result.WithMessages(toSend) with { ExpectedDuration = setupDuration };
    }

    /// <summary>
    /// Builds the board setup of a stored linear actuator: for a stepper a board drives, its driver's setup (see
    /// <see cref="StepperSetup.CreateMessages"/>), without the stop tail, which depends on every stepper
    /// (<see cref="StepperSetup.StopTailMessages"/>). Used when it is added and to set it up again.
    /// </summary>
    /// <param name="entities">The entities it is stored in.</param>
    /// <param name="key">Its key.</param>
    /// <returns>The messages in sending order (none for an actuator no board drives), or why they can't be built,
    /// such as a <see cref="KeyNotFoundException"/> if it isn't stored.</returns>
    public static Result<BoardMessage[]> CreateMessages(Entities entities, ActuatorLinearKey key)
    {
        if (!entities.ActuatorsLinear.TryGetValue(key.Id, out IActuatorLinear? actuator))
            return new KeyNotFoundException($"{key} hasn't been added");
        return actuator is IStepper stepper ? StepperSetup.CreateMessages(entities, stepper) : Array.Empty<BoardMessage>();
    }
}
