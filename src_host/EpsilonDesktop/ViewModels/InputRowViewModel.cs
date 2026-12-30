using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.IoDevices;
using GenericHelpers;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// One row of <see cref="Views.InputsControl"/>: an input <see cref="IoDevice"/> and its current state, with a button
/// that starts watching a digital input that isn't watched yet (<see cref="WatchPinImmediateCommand"/>).
/// </summary>
public partial class InputRowViewModel : ObservableObject
{
    /// <summary>
    /// Shown for a digital input the board doesn't watch, so its state isn't known.
    /// </summary>
    private const string NOT_WATCHED_TEXT = "Not watched";
    /// <summary>
    /// Shown for an analog input: boards don't report analog inputs yet.
    /// </summary>
    private const string NOT_REPORTED_TEXT = "Not reported";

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
    /// The device's key, such as endstop 0.
    /// </summary>
    public IoDeviceKey Key { get; }

    /// <summary>
    /// The device's key as text, such as "Endstop 0".
    /// </summary>
    public string KeyText => Key.ToString();

    /// <summary>
    /// False while the device is inactive (<see cref="EpsilonCore.Machines.MachineStatePredicted.InactiveEntities"/>):
    /// its row is disabled and its name marked.
    /// </summary>
    [ObservableProperty]
    public partial bool IsActive { get; private set; } = true;

    /// <summary>
    /// The device's name, such as "Proximal Endstop", marked "(inactive)" while it is inactive.
    /// </summary>
    [ObservableProperty]
    public partial string Name { get; private set; } = "";

    /// <summary>
    /// The board's name for the device's pin, such as "GPIO4", shown as the name's tooltip.
    /// </summary>
    [ObservableProperty]
    public partial string BoardPinName { get; private set; } = "";

    /// <summary>
    /// The device's current state, such as "Triggered", "Not watched" or "Not reported".
    /// </summary>
    [ObservableProperty]
    public partial string StateText { get; private set; } = "";

    /// <summary>
    /// True if the digital input is active (to highlight it).
    /// </summary>
    [ObservableProperty]
    public partial bool IsTriggered { get; private set; }

    /// <summary>
    /// True for a digital input the board doesn't watch yet, so the Watch button shows.
    /// </summary>
    [ObservableProperty]
    public partial bool CanWatch { get; private set; }

    /// <summary>
    /// Creates a row for an input device.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="key">The device's key.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public InputRowViewModel(EpsilonEngine engine, uint machineId, IoDeviceKey key, IResultMessageLogger resultMessageLogger)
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
    /// <param name="activeText">The text for an active digital input, such as "Triggered".</param>
    /// <param name="inactiveText">The text for an inactive digital input, such as "Not triggered".</param>
    public void Update(InputsViewModel.InputSnapshot snapshot, string activeText, string inactiveText)
    {
        Name = snapshot.IsActive ? snapshot.Name : $"{snapshot.Name} (inactive)";
        IsActive = snapshot.IsActive;
        BoardPinName = snapshot.BoardPinName;
        StateText = !snapshot.IsDigital ? NOT_REPORTED_TEXT
            : snapshot.Active is bool active ? (active ? activeText : inactiveText)
            : NOT_WATCHED_TEXT;
        IsTriggered = snapshot.Active == true;
        CanWatch = snapshot.IsDigital && snapshot.Active is null;
    }

    /// <summary>
    /// Starts watching the digital input with its own debounce, so the board reports its state now and on every
    /// change. Watches are dropped when the board is reset or restarts.
    /// </summary>
    /// <returns>A task that completes once the board has the command or it failed.</returns>
    [RelayCommand]
    private async Task Watch()
    {
        Result result = await Engine.SendImmediateAsync(MachineId, new WatchPinImmediateCommand(Key));
        if (result.IsError)
            ResultMessageLogger.Log($"Error: couldn't watch {Name}: {result.Exception.Message}");
    }
}
