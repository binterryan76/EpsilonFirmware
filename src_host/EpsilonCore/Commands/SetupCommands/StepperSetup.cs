using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using GenericHelpers;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Sets up the driver of an <see cref="IStepper"/> being added: resolves its pins, assigns it one of its board's
/// steppers and builds the <c>CONFIG_STEPPER</c> message. Used by <see cref="AddActuatorLinearCommand"/> and
/// <see cref="AddActuatorRotationalCommand"/>.
/// </summary>
internal static class StepperSetup
{
    /// <summary>
    /// The most steppers one board drives (the <c>steppers</c> mask of <c>MOVE</c> has 8 bits).
    /// </summary>
    public const int MAX_STEPPERS_PER_BOARD = 8;

    /// <summary>
    /// The enable pin id <c>CONFIG_STEPPER</c> sends for a driver without one.
    /// </summary>
    private const byte NO_PIN = 255;

    /// <summary>
    /// Sets up a stepper's driver. A stepper without a <see cref="IStepper.Driver"/> is returned unchanged with no
    /// message.
    /// </summary>
    /// <param name="machine">The machine it is added to.</param>
    /// <param name="stepper">The stepper, with its new id.</param>
    /// <returns>The stepper with its driver's pins as added and its <see cref="IStepper.BoardStepper"/>, and the
    /// message that sets it up on its board (null without a driver); or why it can't be set up.</returns>
    public static Result<(IStepper Stepper, BoardMessage? Message)> Configure(MachineStatePredicted machine, IStepper stepper)
    {
        if (stepper.Driver is not StepperDriver driver)
            return (stepper, (BoardMessage?)null);

        if (stepper.BoardId < 0 || !machine.Entities.Boards.TryGetValue((uint)stepper.BoardId, out Board? board))
            return new ArgumentException($"Board {stepper.BoardId} of stepper '{stepper.Name}' doesn't exist in machine '{machine.Name}'.");

        Result<Pin> step = FindOutput(machine, stepper, driver.Step, "step");
        if (step.IsError)
            return step.Exception!;
        Result<Pin> direction = FindOutput(machine, stepper, driver.Direction, "direction");
        if (direction.IsError)
            return direction.Exception!;
        Pin? enable = null;
        if (driver.Enable is not null)
        {
            Result<Pin> found = FindOutput(machine, stepper, driver.Enable, "enable");
            if (found.IsError)
                return found.Exception!;
            enable = found.Value;
        }

        int used = machine.Entities.ActuatorsLinear.Values.Cast<IActuator>()
            .Concat(machine.Entities.ActuatorsRotational.Values)
            .OfType<IStepper>()
            .Count(other => other.BoardId == stepper.BoardId && other.BoardStepper is not null);
        if (used >= MAX_STEPPERS_PER_BOARD)
            return new ArgumentException($"Board '{board.Name}' already drives {MAX_STEPPERS_PER_BOARD} steppers, the most a board can.");

        byte boardStepper = (byte)used;
        StepperDriver resolved = driver with { Step = step.Value!, Direction = direction.Value!, Enable = enable };
        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.CONFIG_STEPPER),
            boardStepper, step.Value!.BoardsPinId, direction.Value!.BoardsPinId, enable?.BoardsPinId ?? NO_PIN,
            driver.InvertDirection, driver.EnableHigh);
        if (message.IsError)
            return message.Exception!;

        return (stepper.WithDriver(resolved, boardStepper), message.Value);
    }

    /// <summary>
    /// Finds a driver pin among the machine's pins and checks it is a digital output on the stepper's board that no
    /// live adjustment can change.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <param name="stepper">The stepper.</param>
    /// <param name="pin">The pin as given.</param>
    /// <param name="role">What the pin does, for messages.</param>
    /// <returns>The pin as added, or why it can't be used.</returns>
    private static Result<Pin> FindOutput(MachineStatePredicted machine, IStepper stepper, Pin pin, string role)
    {
        Result<Pin> added = AddPinCommand.FindAdded(machine, pin);
        if (added.IsError)
            return added.Exception!;
        Pin found = added.Value!;
        if (found.BoardId != (uint)stepper.BoardId)
            return new ArgumentException($"The {role} pin '{found.Name}' of stepper '{stepper.Name}' is on board {found.BoardId}, not on the stepper's board {stepper.BoardId}.");
        if (!found.IsOutput || !found.IsDigital)
            return new ArgumentException($"The {role} pin '{found.Name}' of stepper '{stepper.Name}' must be a digital output.");
        if (found.LiveAdjustable)
            return new ArgumentException($"Pin '{found.Name}' is live adjustable, so it can't be the {role} pin of stepper '{stepper.Name}'.");
        return found;
    }
}
