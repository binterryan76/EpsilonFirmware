using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using UnitsNet;
using UnitsNet.Units;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// One row of <see cref="Views.HeatersControl"/>: a temperature controller, its last reported temperature and power,
/// and the commands to set its target or turn it off.
/// </summary>
public partial class HeaterRowViewModel : ObservableObject
{
    /// <summary>
    /// Shown for a heater that is off, instead of its target.
    /// </summary>
    private const string OFF_TEXT = "OFF";
    /// <summary>
    /// Shown before the board reports a value.
    /// </summary>
    private const string NO_READING_TEXT = "--";

    /// <summary>
    /// The engine running the machine.
    /// </summary>
    private EpsilonEngine Engine { get; init; }
    /// <summary>
    /// Id of the machine queue.
    /// </summary>
    private uint MachineId { get; init; }
    /// <summary>
    /// Logger for messages to the user.
    /// </summary>
    private IResultMessageLogger ResultMessageLogger { get; init; }
    /// <summary>
    /// The highest target the controller accepts, used to refuse a typed target before it is queued.
    /// </summary>
    private Temperature MaxTargetTemp { get; set; }
    /// <summary>
    /// The unit temperatures are shown in and typed in.
    /// </summary>
    private TemperatureUnit DisplayUnit { get; set; }

    /// <summary>
    /// Id of the temperature controller.
    /// </summary>
    public uint ControllerId { get; }

    /// <summary>
    /// Name of the temperature controller.
    /// </summary>
    [ObservableProperty]
    public partial string Name { get; private set; } = "";

    /// <summary>
    /// The last reported temperature and the target, such as "216 -> 213" or "102 -> OFF".
    /// </summary>
    [ObservableProperty]
    public partial string TemperatureText { get; private set; } = $"{NO_READING_TEXT} -> {OFF_TEXT}";

    /// <summary>
    /// The current set point, such as "213 °C", or "OFF".
    /// </summary>
    [ObservableProperty]
    public partial string SetPointText { get; private set; } = OFF_TEXT;

    /// <summary>
    /// The last reported heater power, such as "45%".
    /// </summary>
    [ObservableProperty]
    public partial string PowerText { get; private set; } = NO_READING_TEXT;

    /// <summary>
    /// False while the controller is inactive (<see cref="EpsilonCore.Machines.MachineStatePredicted.InactiveEntities"/>):
    /// its row is disabled and its name marked.
    /// </summary>
    [ObservableProperty]
    public partial bool IsActive { get; private set; } = true;

    /// <summary>
    /// The new target as typed by the user, in <see cref="DisplayUnit"/>.
    /// </summary>
    [ObservableProperty]
    public partial string NewTargetText { get; set; } = "";

    /// <summary>
    /// Creates a row for a temperature controller.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="controllerId">Id of the temperature controller.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public HeaterRowViewModel(EpsilonEngine engine, uint machineId, uint controllerId, IResultMessageLogger resultMessageLogger)
    {
        Engine = engine;
        MachineId = machineId;
        ControllerId = controllerId;
        ResultMessageLogger = resultMessageLogger;
    }

    /// <summary>
    /// Shows new values. Call on the UI thread.
    /// </summary>
    /// <param name="snapshot">The controller's state and last readings.</param>
    public void Update(HeatersViewModel.HeaterSnapshot snapshot)
    {
        DisplayUnit = snapshot.DisplayUnit;
        MaxTargetTemp = snapshot.MaxTargetTemp;
        Name = snapshot.IsActive ? snapshot.Name : $"{snapshot.Name} (inactive)";
        IsActive = snapshot.IsActive;

        string current = snapshot.Temperature is { } temperature ? Format(temperature) : NO_READING_TEXT;
        string target = snapshot.Target is { } setPoint ? Format(setPoint) : OFF_TEXT;
        TemperatureText = $"{current} -> {target}";
        SetPointText = snapshot.Target is { } on ? $"{Format(on)} {Temperature.GetAbbreviation(DisplayUnit)}" : OFF_TEXT;
        PowerText = snapshot.Power is { } power ? $"{Math.Round(power * 100):0}%" : NO_READING_TEXT;
    }

    /// <summary>
    /// Formats a temperature as a whole number in <see cref="DisplayUnit"/>.
    /// </summary>
    /// <param name="temperature">The temperature.</param>
    /// <returns>The number, such as "213".</returns>
    private string Format(Temperature temperature) => $"{Math.Round(temperature.ToUnit(DisplayUnit).Value):0}";

    /// <summary>
    /// Queues a <see cref="SetTargetTempCommand"/> to <see cref="NewTargetText"/>, or a <see cref="TurnHeaterOffCommand"/>
    /// if it is 0. Refuses a target that isn't a number or is above the controller's highest target, so a typo
    /// doesn't stop the machine with an invalid command.
    /// </summary>
    [RelayCommand]
    private void SetTarget()
    {
        if (!double.TryParse(NewTargetText.Trim(), out double value))
        {
            ResultMessageLogger.Log($"Error: '{NewTargetText}' isn't a temperature.");
            return;
        }

        if (value == 0)
        {
            TurnOff();
            return;
        }

        Temperature target = Temperature.From(value, DisplayUnit);

        if (target > MaxTargetTemp)
        {
            ResultMessageLogger.Log($"Error: {Name}'s target can't be above {Format(MaxTargetTemp)} {Temperature.GetAbbreviation(DisplayUnit)}.");
            return;
        }

        if (target.Kelvins <= 0)
        {
            ResultMessageLogger.Log($"Error: '{NewTargetText}' is below absolute zero.");
            return;
        }

        Engine.EnqueueCommand(MachineId, new SetTargetTempCommand(ControllerId, target));
        NewTargetText = "";
    }

    /// <summary>
    /// Queues a <see cref="TurnHeaterOffCommand"/> for this controller.
    /// </summary>
    [RelayCommand]
    private void TurnOff() => Engine.EnqueueCommand(MachineId, new TurnHeaterOffCommand(ControllerId));
}
