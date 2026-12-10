using EpsilonCore.Actuator;
using EpsilonCore.Boards;
using EpsilonCore.Communication;
using EpsilonCore.Machines;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// What setting up a stepper gives: the stepper as added, the messages for its boards, and a warning, if any.
/// </summary>
/// <param name="Stepper">The stepper with its driver's pins as added and its <see cref="IStepper.BoardStepper"/>.</param>
/// <param name="Messages"><c>CONFIG_STEPPER</c> for its board, then <c>CONFIG_STOP_TAIL</c> for every board with
/// steppers; empty without a driver.</param>
/// <param name="Warning">Why the setup is allowed but questionable, or null.</param>
internal sealed record StepperSetupResult(IStepper Stepper, IReadOnlyList<BoardMessage> Messages, string? Warning);

/// <summary>
/// Sets up the driver of an <see cref="IStepper"/> being added: resolves its pins, assigns it one of its board's
/// steppers and builds the <c>CONFIG_STEPPER</c> message, and sends the machine's stop tail (the longest
/// <see cref="StepperLimits.StopTailSeconds"/> of its steppers) to every board with steppers. Used by
/// <see cref="AddActuatorLinearCommand"/> and <see cref="AddActuatorRotationalCommand"/>.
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
    /// message. Warns when steppers end up on more than one board: they then move together only as well as clock
    /// sync keeps the boards together.
    /// </summary>
    /// <param name="machine">The machine it is added to.</param>
    /// <param name="stepper">The stepper, with its new id.</param>
    /// <returns>The stepper as added, its boards' messages and any warning; or why it can't be set up.</returns>
    public static Result<StepperSetupResult> Configure(MachineStatePredicted machine, IStepper stepper)
    {
        if (stepper.Driver is not StepperDriver driver)
            return new StepperSetupResult(stepper, [], null);

        StepperLimits limits = stepper.Limits;
        if (!(limits.SquareCornerSpeed > 0) || !(limits.StopTailDeceleration > 0) || !(limits.BabystepAcceleration > 0))
            return new ArgumentException($"Stepper '{stepper.Name}' needs a square corner speed, stop tail deceleration and babystep acceleration above 0.");
        if (limits.InstantStopSpeed < limits.SquareCornerSpeed)
            return new ArgumentException($"The instant-stop speed of stepper '{stepper.Name}' can't be below its square corner speed, which already stops at once at every corner.");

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

        List<IStepper> driven = [.. DrivenSteppers(machine)];
        int used = driven.Count(other => other.BoardId == stepper.BoardId);
        if (used >= MAX_STEPPERS_PER_BOARD)
            return new ArgumentException($"Board '{board.Name}' already drives {MAX_STEPPERS_PER_BOARD} steppers, the most a board can.");

        byte boardStepper = (byte)used;
        StepperDriver resolved = driver with { Step = step.Value!, Direction = direction.Value!, Enable = enable };
        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.CONFIG_STEPPER),
            boardStepper, step.Value!.BoardsPinId, direction.Value!.BoardsPinId, enable?.BoardsPinId ?? NO_PIN,
            driver.InvertDirection, driver.EnableHigh, Substeps(limits.InstantStopSpeed),
            Substeps(limits.SquareCornerSpeed), Substeps(limits.BabystepAcceleration));
        if (message.IsError)
            return message.Exception!;
        List<BoardMessage> messages = [message.Value!];

        // Every board stops over the same tail, so it is resent to all of them whenever a stepper joins.
        IStepper added = stepper.WithDriver(resolved, boardStepper);
        driven.Add(added);
        Duration stopTail = Duration.FromSeconds(driven.Max(other => other.Limits.StopTailSeconds));
        foreach (int boardId in driven.Select(other => other.BoardId).Distinct().Order())
        {
            Result<BoardMessage> tail = BoardMessage.Encode(machine.Entities.Boards[(uint)boardId].CommunicatorId,
                nameof(CommandCode.CONFIG_STOP_TAIL), stopTail);
            if (tail.IsError)
                return tail.Exception!;
            messages.Add(tail.Value!);
        }

        IStepper? elsewhere = driven.FirstOrDefault(other => other.BoardId != stepper.BoardId);
        string? warning = elsewhere is null ? null :
            $"Stepper '{stepper.Name}' is on board '{board.Name}' but stepper '{elsewhere.Name}' is on board {elsewhere.BoardId}: " +
            "steppers on different boards move together only as well as clock sync keeps the boards together";
        return new StepperSetupResult(added, messages, warning);
    }

    /// <summary>
    /// The machine's steppers that a board drives.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>Each stepper with a <see cref="IStepper.BoardStepper"/>.</returns>
    public static IEnumerable<IStepper> DrivenSteppers(MachineStatePredicted machine) =>
        machine.Entities.ActuatorsLinear.Values.Cast<IActuator>()
            .Concat(machine.Entities.ActuatorsRotational.Values)
            .OfType<IStepper>()
            .Where(other => other.BoardStepper is not null);

    /// <summary>
    /// Converts a rate in microsteps to the substeps <c>CONFIG_STEPPER</c> sends.
    /// </summary>
    /// <param name="microsteps">Microsteps per second (or per second squared).</param>
    /// <returns>Substeps, rounded.</returns>
    private static ulong Substeps(double microsteps) =>
        (ulong)Math.Round(microsteps * Planning.CurveFitter.SUBSTEPS_PER_MICROSTEP);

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
