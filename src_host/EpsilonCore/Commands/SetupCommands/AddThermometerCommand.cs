using EpsilonCore.Boards;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Thermal;
using EpsilonProtocol;
using GenericHelpers;

namespace EpsilonCore.Commands.SetupCommands;

/// <summary>
/// Adds a <see cref="Thermometer"/> to a machine and sets it up on its board (<c>CONFIG_THERMISTOR</c>), which then
/// reports its temperature about every 250 ms into <see cref="MachineStateMeasured.Temperatures"/>. Its pin must have
/// been added as an analog input (not an output, not digital), and a board reads at most
/// <see cref="MAX_THERMOMETERS_PER_BOARD"/> thermometers.
/// </summary>
/// <param name="Thermometer">The thermometer.</param>
/// <param name="Source"><inheritdoc cref="ICommand.Source" path="/summary"/></param>
public record AddThermometerCommand(Thermometer Thermometer, CommandSource? Source = null) : ICommand
{
    /// <summary>
    /// The most thermometers one board reads (<c>thermal::MAX_THERMOMETERS</c> in the firmware).
    /// </summary>
    public const int MAX_THERMOMETERS_PER_BOARD = 8;

    /// <inheritdoc />
    public string Description => $"Add thermometer '{Thermometer.Name}' to a machine";

    /// <inheritdoc />
    public bool RequiresZeroVelocity => false;

    /// <inheritdoc />
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine)
    {
        if (Thermometer.PullupResistance.Ohms <= 0)
            return QueuedCommand.Error(this, $"The pull-up resistance of thermometer '{Thermometer.Name}' must be positive");
        Thermistor thermistor = Thermometer.Thermistor;
        if (!double.IsFinite(thermistor.A) || !double.IsFinite(thermistor.B) || !double.IsFinite(thermistor.C) || thermistor.B == 0)
            return QueuedCommand.Error(this, $"The thermistor of thermometer '{Thermometer.Name}' has invalid coefficients");

        Result<Pin> found = AddPinCommand.FindAdded(initialMachine, Thermometer.Pin);
        if (found.IsError)
            return QueuedCommand.Error(this, found.Exception.Message);
        Pin pin = found.Value!;
        if (pin.IsOutput || pin.IsDigital)
            return QueuedCommand.Error(this, $"Pin '{pin.Name}' of thermometer '{Thermometer.Name}' must be added as an analog input");
        if (!initialMachine.Entities.Boards.TryGetValue(pin.BoardId, out Board? board))
            return QueuedCommand.Error(this, $"Machine '{initialMachine.Name}' doesn't contain board {pin.BoardId} of thermometer '{Thermometer.Name}'");

        IEnumerable<Thermometer> onBoard = initialMachine.Entities.Thermometers.Values.Where(other => other.Pin.BoardId == pin.BoardId);
        if (onBoard.Any(other => other.Pin.BoardsPinId == pin.BoardsPinId))
            return QueuedCommand.Error(this, $"Pin '{pin.Name}' is already read by another thermometer");
        if (onBoard.Count() >= MAX_THERMOMETERS_PER_BOARD)
            return QueuedCommand.Error(this, $"Board '{board.Name}' already reads {MAX_THERMOMETERS_PER_BOARD} thermometers, the most a board can");

        uint id = initialMachine.Entities.Thermometers.NextId();
        MachineStatePredicted resultantMachine = initialMachine with
        {
            Entities = initialMachine.Entities with
            {
                Thermometers = initialMachine.Entities.Thermometers.Add(id, Thermometer with { Pin = pin }),
            },
        };

        Result<BoardMessage[]> messages = CreateMessages(resultantMachine.Entities, new ThermometerKey(id));
        if (messages.IsError)
            return QueuedCommand.Error(this, messages.Exception!.Message);

        QueuedCommand result = initialMachine.Entities.Thermometers.Values.Any(other => other.Name == Thermometer.Name)
            ? QueuedCommand.Warning(this,
                $"A thermometer with the same name '{Thermometer.Name}' has already been added to machine '{initialMachine.Name}'",
                initialMachine, resultantMachine)
            : QueuedCommand.Success(this, initialMachine, resultantMachine);
        return result.WithMessages(messages.Value!.Select(message => (Result<BoardMessage>)message));
    }

    /// <summary>
    /// Builds the board setup of a stored thermometer: <c>CONFIG_THERMISTOR</c> with its pin, pull-up and thermistor
    /// coefficients. Used when it is added and to set it up again.
    /// </summary>
    /// <param name="entities">The entities it is stored in, with its board.</param>
    /// <param name="key">Its key.</param>
    /// <returns>The message, or why it can't be built, such as a <see cref="KeyNotFoundException"/> if it isn't
    /// stored.</returns>
    public static Result<BoardMessage[]> CreateMessages(Entities entities, ThermometerKey key)
    {
        if (!entities.Thermometers.TryGetValue(key.Id, out Thermometer? thermometer))
            return new KeyNotFoundException($"{key} hasn't been added");
        if (!entities.Boards.TryGetValue(thermometer.Pin.BoardId, out Board? board))
            return new ArgumentException($"Board {thermometer.Pin.BoardId} of thermometer '{thermometer.Name}' doesn't exist");
        Thermistor thermistor = thermometer.Thermistor;
        Result<BoardMessage> message = BoardMessage.Encode(board.CommunicatorId, nameof(CommandCode.CONFIG_THERMISTOR),
            thermometer.Pin.BoardsPinId, thermometer.PullupResistance.Ohms, thermistor.A, thermistor.B, thermistor.C);
        return message.IsError ? message.Exception! : new[] { message.Value! };
    }
}
