using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using GenericHelpers;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// One row of <see cref="Views.OutputPinsControl"/>: a live adjustable output pin and the commands to set it low, high
/// or to a typed percentage, each sent at once with a <see cref="SetPinOutputCommand"/>.
/// </summary>
public partial class OutputPinRowViewModel : ObservableObject
{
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
    /// True if the pin only takes 0 or 1 (so only 0% or 100%).
    /// </summary>
    private bool IsDigital { get; set; }

    /// <summary>
    /// Id of the pin.
    /// </summary>
    public uint PinId { get; }

    /// <summary>
    /// What the pin is for, such as "FAN1 (LED)".
    /// </summary>
    [ObservableProperty]
    public partial string Name { get; private set; } = "";

    /// <summary>
    /// The board's name for the pin, such as "GPIO17", shown as the name's tooltip.
    /// </summary>
    [ObservableProperty]
    public partial string BoardPinName { get; private set; } = "";

    /// <summary>
    /// The value to set, in percent, as typed by the user.
    /// </summary>
    [ObservableProperty]
    public partial string ValuePercentText { get; set; } = "";

    /// <summary>
    /// Creates a row for an output pin.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="pinId">Id of the pin.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public OutputPinRowViewModel(EpsilonEngine engine, uint machineId, uint pinId, IResultMessageLogger resultMessageLogger)
    {
        Engine = engine;
        MachineId = machineId;
        PinId = pinId;
        ResultMessageLogger = resultMessageLogger;
    }

    /// <summary>
    /// Shows new values. Call on the UI thread.
    /// </summary>
    /// <param name="snapshot">The pin's state.</param>
    public void Update(OutputPinsViewModel.OutputPinSnapshot snapshot)
    {
        Name = snapshot.Name;
        BoardPinName = snapshot.BoardPinName;
        IsDigital = snapshot.IsDigital;
    }

    /// <summary>
    /// Sets the pin's output to 0.
    /// </summary>
    /// <returns>A task that completes once the board has the command or it failed.</returns>
    [RelayCommand]
    private Task SetLow() => Send(0);

    /// <summary>
    /// Sets the pin's output to 1.
    /// </summary>
    /// <returns>A task that completes once the board has the command or it failed.</returns>
    [RelayCommand]
    private Task SetHigh() => Send(1);

    /// <summary>
    /// Sets the pin's output to <see cref="ValuePercentText"/> (0 to 100, a trailing "%" allowed). Refuses text that
    /// isn't a number, is out of range, or is neither 0 nor 100 for a digital pin, before anything is sent.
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
            ResultMessageLogger.Log($"Error: {Name} is a digital pin, so it can only be set to 0% or 100%.");
            return;
        }

        await Send(percent / 100.0);
    }

    /// <summary>
    /// Sends a <see cref="SetPinOutputCommand"/> for this pin, without blocking the UI thread, and logs an error if
    /// it fails.
    /// </summary>
    /// <param name="value">The output, from 0 to 1.</param>
    /// <returns>A task that completes once the board has the command or it failed.</returns>
    private async Task Send(double value)
    {
        Result result = await Engine.SendImmediateAsync(MachineId, new SetPinOutputCommand(PinId, value));
        if (result.IsError)
            ResultMessageLogger.Log($"Error: couldn't set {Name}: {result.Exception.Message}");
    }
}
