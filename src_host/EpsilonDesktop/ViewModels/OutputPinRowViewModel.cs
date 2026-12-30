using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.IoDevices;
using GenericHelpers;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// One row of <see cref="Views.OutputPinsControl"/>: a live adjustable output <see cref="IoDevice"/> and the commands
/// to turn it off, on or to a typed percentage, each sent at once with a <see cref="SetPinOutputImmediateCommand"/>.
/// </summary>
public partial class OutputPinRowViewModel : ObservableObject
{
    /// <summary>
    /// Shown for an output that hasn't been set since its board was reset, so its value isn't known.
    /// </summary>
    private const string UNKNOWN_TEXT = "Unknown";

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
    /// True if the device only takes 0 or 1 (so only 0% or 100%).
    /// </summary>
    private bool IsDigital { get; set; }

    /// <summary>
    /// The device's key, such as fan 0.
    /// </summary>
    public IoDeviceKey Key { get; }

    /// <summary>
    /// The device's key as text, such as "Fan 0".
    /// </summary>
    public string KeyText => Key.ToString();

    /// <summary>
    /// False while the device is inactive (<see cref="EpsilonCore.Machines.MachineStatePredicted.InactiveEntities"/>):
    /// its row is disabled and its name marked.
    /// </summary>
    [ObservableProperty]
    public partial bool IsActive { get; private set; } = true;

    /// <summary>
    /// The device's name, such as "Hotend Fan".
    /// </summary>
    [ObservableProperty]
    public partial string Name { get; private set; } = "";

    /// <summary>
    /// The board's name for the device's pin, such as "GPIO17", shown as the name's tooltip.
    /// </summary>
    [ObservableProperty]
    public partial string BoardPinName { get; private set; } = "";

    /// <summary>
    /// The value the device was last set to: "On" or "Off" for a digital output, a percentage such as "40%" for an
    /// analog one, or "Unknown" if it hasn't been set since its board was reset.
    /// </summary>
    [ObservableProperty]
    public partial string ValueText { get; private set; } = UNKNOWN_TEXT;

    /// <summary>
    /// The value to set, in percent, as typed by the user.
    /// </summary>
    [ObservableProperty]
    public partial string ValuePercentText { get; set; } = "";

    /// <summary>
    /// Creates a row for an output device.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="key">The device's key.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public OutputPinRowViewModel(EpsilonEngine engine, uint machineId, IoDeviceKey key, IResultMessageLogger resultMessageLogger)
    {
        Engine = engine;
        MachineId = machineId;
        Key = key;
        ResultMessageLogger = resultMessageLogger;
    }

    /// <summary>
    /// Shows new values. Call on the UI thread.
    /// </summary>
    /// <param name="snapshot">The device's state.</param>
    public void Update(OutputPinsViewModel.OutputPinSnapshot snapshot)
    {
        Name = snapshot.IsActive ? snapshot.Name : $"{snapshot.Name} (inactive)";
        IsActive = snapshot.IsActive;
        BoardPinName = snapshot.BoardPinName;
        IsDigital = snapshot.IsDigital;
        ValueText = snapshot.Value switch
        {
            null => UNKNOWN_TEXT,
            double value when snapshot.IsDigital => value >= 0.5 ? "On" : "Off",
            double value => $"{Math.Round(value * 100):0}%",
        };
    }

    /// <summary>
    /// Turns the device off (0).
    /// </summary>
    /// <returns>A task that completes once the board has the command or it failed.</returns>
    [RelayCommand]
    private Task SetOff() => Send(0);

    /// <summary>
    /// Turns the device fully on (1).
    /// </summary>
    /// <returns>A task that completes once the board has the command or it failed.</returns>
    [RelayCommand]
    private Task SetOn() => Send(1);

    /// <summary>
    /// Sets the device to <see cref="ValuePercentText"/> (0 to 100, a trailing "%" allowed). Refuses text that isn't a
    /// number, is out of range, or is neither 0 nor 100 for a digital device, before anything is sent.
    /// </summary>
    /// <returns>A task that completes once the board has the command or it failed.</returns>
    [RelayCommand]
    private async Task SetValue()
    {
        if (!double.TryParse(ValuePercentText.Trim().TrimEnd('%'), out double percent) || !double.IsFinite(percent))
        {
            ResultMessageLogger.Log($"Error: '{ValuePercentText}' isn't a percentage.");
            return;
        }

        if (percent < 0 || percent > 100)
        {
            ResultMessageLogger.Log($"Error: {Name}'s value must be from 0% to 100% but was {percent}%.");
            return;
        }

        if (IsDigital && percent is not (0 or 100))
        {
            ResultMessageLogger.Log($"Error: {Name} is a digital output, so it can only be set to 0% or 100%.");
            return;
        }

        await Send(percent / 100.0);
    }

    /// <summary>
    /// Sends a <see cref="SetPinOutputImmediateCommand"/> for this device, without blocking the UI thread, and logs an error if
    /// it fails.
    /// </summary>
    /// <param name="value">How far on, from 0 to 1.</param>
    /// <returns>A task that completes once the board has the command or it failed.</returns>
    private async Task Send(double value)
    {
        Result result = await Engine.SendImmediateAsync(MachineId, new SetPinOutputImmediateCommand(Key, value));
        if (result.IsError)
            ResultMessageLogger.Log($"Error: couldn't set {Name}: {result.Exception.Message}");
    }
}
