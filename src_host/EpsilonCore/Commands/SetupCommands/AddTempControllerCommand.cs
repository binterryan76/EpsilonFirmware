using EpsilonCore.Boards;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Thermal;
using EpsilonProtocol;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a <see cref="TempController"/> to a machine and sets it up on its board (<c>CONFIG_HEATER</c>): the board then
/// holds the heater at the target set with <see cref="ThermalCommands.SetTargetTempCommand"/>, checks it (see
/// <see cref="HeaterVerification"/>) and faults if it runs away or its thermistor fails. The heater and the thermometer
/// must have been added, be on the same board and the heater not be driven by another controller. The heater starts
/// off (<see cref="Heater.Activated"/> becomes false). A board runs at most <see cref="MAX_CONTROLLERS_PER_BOARD"/>.
/// </summary>
/// <param name="Controller">The controller. Its <see cref="TempController.Id"/> and
/// <see cref="TempController.BoardId"/> are set here.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddTempControllerCommand(TempController Controller, CommandSource? Source = null) : ICommand
{
    /// <summary>
    /// The most temperature controllers one board runs (<c>thermal::MAX_HEATERS</c> in the firmware).
    /// </summary>
    public const int MAX_CONTROLLERS_PER_BOARD = 8;

    /// <inheritdoc />
    public string Description => $"Add temperature controller '{Controller.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        string? invalid = Validate();
        if (invalid is not null)
            return QueuedCommand.Error(this, invalid);

        Entities entities = initialMachine.Entities;
        if (!entities.Heaters.TryGetValue(Controller.HeaterId, out Heater? heater))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' doesn't contain heater {Controller.HeaterId} of temperature controller '{Controller.Name}'");
        if (!entities.Thermometers.TryGetValue(Controller.ThermometerId, out Thermometer? thermometer))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' doesn't contain thermometer {Controller.ThermometerId} of temperature controller '{Controller.Name}'");
        if (heater.Pin.BoardId != thermometer.Pin.BoardId)
            return QueuedCommand.Error(this, $"Heater '{heater.Name}' and thermometer '{thermometer.Name}' must be on the same board");
        if (!entities.Boards.TryGetValue(heater.Pin.BoardId, out Board? board))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' doesn't contain board {heater.Pin.BoardId} of heater '{heater.Name}'");
        if (entities.TempControllers.Values.Any(other => other.HeaterId == Controller.HeaterId))
            return QueuedCommand.Error(this, $"Heater '{heater.Name}' is already driven by another temperature controller");
        if (entities.TempControllers.Values.Count(other => other.BoardId == board.Id) >= MAX_CONTROLLERS_PER_BOARD)
            return QueuedCommand.Error(this, $"Board '{board.Name}' already runs {MAX_CONTROLLERS_PER_BOARD} temperature controllers, the most a board can");

        uint id = entities.TempControllers.NextId();
        TempController controller = Controller with { Id = id, BoardId = board.Id };
        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = entities with
            {
                TempControllers = entities.TempControllers.Add(id, controller),
                Heaters = entities.Heaters.SetItem(Controller.HeaterId, heater with { Activated = false }),
            },
        };

        Result<BoardMessage[]> messages = CreateMessages(resultantMachine.Entities, new TempControllerKey(id));
        if (messages.IsError)
            return QueuedCommand.Error(this, messages.Exception!.Message);

        QueuedCommand result = entities.TempControllers.ContainsEntityWithName(controller.Name)
            ? QueuedCommand.Warning(this,
                $"A temperature controller with the same name '{controller.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine, resultantMachine)
            : QueuedCommand.Success(this, initialMachine, resultantMachine);
        return result.WithMessages(messages.Value!.Select(message => (Result<BoardMessage>)message));
    }

    /// <summary>
    /// Builds the board setup of a stored temperature controller: <c>CONFIG_HEATER</c> with its heater's and
    /// thermometer's pins, PID gains, limits and verification. Used when it is added and to set it up again; its
    /// thermometer must be set up first.
    /// </summary>
    /// <param name="entities">The entities it is stored in, with its board, heater and thermometer.</param>
    /// <param name="key">Its key.</param>
    /// <returns>The message, or why it can't be built, such as a <see cref="KeyNotFoundException"/> if it isn't
    /// stored.</returns>
    public static Result<BoardMessage[]> CreateMessages(Entities entities, TempControllerKey key)
    {
        if (!entities.TempControllers.TryGetValue(key.Id, out TempController? controller))
            return new KeyNotFoundException($"{key} hasn't been added");
        if (!entities.Heaters.TryGetValue(controller.HeaterId, out Heater? heater))
            return new ArgumentException($"Heater {controller.HeaterId} of temperature controller '{controller.Name}' doesn't exist");
        if (!entities.Thermometers.TryGetValue(controller.ThermometerId, out Thermometer? thermometer))
            return new ArgumentException($"Thermometer {controller.ThermometerId} of temperature controller '{controller.Name}' doesn't exist");
        if (!entities.Boards.TryGetValue(controller.BoardId, out Board? board))
            return new ArgumentException($"Board {controller.BoardId} of temperature controller '{controller.Name}' doesn't exist");

        HeaterVerification verification = controller.Verification;
        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.CONFIG_HEATER),
            controller.Id, heater.Pin.BoardsPinId, thermometer.Pin.BoardsPinId,
            controller.Pid.Kp, controller.Pid.Ki, controller.Pid.Kd, controller.MaxPower, controller.PwmPeriod,
            controller.MinTemp, controller.MaxTemp, controller.MaxTargetTemp,
            verification.Hysteresis, (uint)Math.Ceiling(verification.MaxErrorKelvinSeconds), verification.GainTime,
            verification.HeatingGain);
        return message.IsError ? message.Exception! : new[] { message.Value! };
    }

    /// <summary>
    /// Checks the controller's own values.
    /// </summary>
    /// <returns>Why the controller is invalid, or null if it is valid.</returns>
    private string? Validate()
    {
        PidGains pid = Controller.Pid;
        if (!(pid.Kp >= 0 && pid.Ki >= 0 && pid.Kd >= 0) || !double.IsFinite(pid.Kp + pid.Ki + pid.Kd))
            return $"The PID gains of temperature controller '{Controller.Name}' must be finite and not negative";
        if (!(Controller.MaxPower > 0 && Controller.MaxPower <= 1))
            return $"The max power of temperature controller '{Controller.Name}' must be above 0 and at most 1";
        if (Controller.PwmPeriod < Duration.FromMilliseconds(1) || Controller.PwmPeriod > Duration.FromSeconds(10))
            return $"The PWM period of temperature controller '{Controller.Name}' must be from 1 ms to 10 s";
        if (Controller.MinTemp.Kelvins <= 0 || Controller.MinTemp >= Controller.MaxTargetTemp || Controller.MaxTargetTemp > Controller.MaxTemp)
            return $"Temperature controller '{Controller.Name}' needs min temp < max target temp <= max temp, above 0 K";
        HeaterVerification verification = Controller.Verification;
        if (verification.Hysteresis.Kelvins < 0 || verification.MaxErrorKelvinSeconds <= 0 ||
            verification.GainTime <= Duration.Zero || verification.HeatingGain.Kelvins <= 0)
            return $"The heater verification of temperature controller '{Controller.Name}' must have a positive error, gain time and gain, and a hysteresis of 0 or more";
        return null;
    }
}
