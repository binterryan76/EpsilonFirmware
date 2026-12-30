using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using System.Collections.ObjectModel;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for an <see cref="Views.InputsControl"/>: one <see cref="InputRowViewModel"/> per input
/// <see cref="IoDevice"/> that <see cref="InputsViewModel(EpsilonEngine, uint, IResultMessageLogger, string, Func{IoDevice, bool}, string, string)"/>'s
/// filter takes, with its current state from <see cref="MachineStateMeasured.DigitalInputs"/>. The machine tab has two:
/// its endstops and Z probes, and every other input.
/// </summary>
public partial class InputsViewModel : ObservableObject
{
    /// <summary>
    /// An input device's values, read on the trigger thread and shown on the UI thread.
    /// </summary>
    /// <param name="Key">The device's key, such as endstop 0.</param>
    /// <param name="Name">The device's name, such as "Proximal Endstop".</param>
    /// <param name="BoardPinName">The board's name for its pin, such as "GPIO4".</param>
    /// <param name="IsDigital">True for a <see cref="DigitalInput"/>, false for an <see cref="AnalogInput"/>.</param>
    /// <param name="Active">The digital input's latest state (true if active), or null if it isn't watched or is
    /// analog.</param>
    /// <param name="IsActive">False if the device is inactive (its board detached, say).</param>
    public record InputSnapshot(IoDeviceKey Key, string Name, string BoardPinName, bool IsDigital, bool? Active, bool IsActive);

    /// <summary>
    /// The engine running the machine.
    /// </summary>
    private EpsilonEngine Engine { get; init; }
    /// <summary>
    /// Id of the machine queue shown.
    /// </summary>
    private uint MachineId { get; init; }
    /// <summary>
    /// Logger for messages to the user.
    /// </summary>
    private IResultMessageLogger ResultMessageLogger { get; init; }
    /// <summary>
    /// Which input devices are shown.
    /// </summary>
    private Func<IoDevice, bool> Filter { get; init; }
    /// <summary>
    /// The text shown for an active digital input, such as "Triggered".
    /// </summary>
    private string ActiveText { get; init; }
    /// <summary>
    /// The text shown for an inactive digital input, such as "Not triggered".
    /// </summary>
    private string InactiveText { get; init; }

    /// <summary>
    /// One row per shown input device, in key order. Changed only on the UI thread.
    /// </summary>
    public ObservableCollection<InputRowViewModel> Inputs { get; } = [];

    /// <summary>
    /// Creates the view model and adds triggers that refresh it when a resolved command changes the machine's I/O
    /// devices, when entities become inactive or active again, and when a watched digital input changes.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    /// <param name="name">What the inputs are, such as "endstops", for the triggers' names.</param>
    /// <param name="filter">Which input devices to show; outputs are never shown.</param>
    /// <param name="activeText">The text shown for an active digital input, such as "Triggered".</param>
    /// <param name="inactiveText">The text shown for an inactive digital input, such as "Not triggered".</param>
    public InputsViewModel(EpsilonEngine engine, uint machineId, IResultMessageLogger resultMessageLogger, string name,
        Func<IoDevice, bool> filter, string activeText, string inactiveText)
    {
        Engine = engine;
        MachineId = machineId;
        ResultMessageLogger = resultMessageLogger;
        Filter = filter;
        ActiveText = activeText;
        InactiveText = inactiveText;

        if (engine.GetMachine(machineId) is { } machine)
            Refresh(machine);

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<CommandResolvedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show {name}",
                (e, _) => DevicesChanged(e.Command.InitialMachine, e.Command.ResultantMachine),
                (_, machine) => Refresh(machine))));

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<EntitiesActivityChangedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show inactive {name}", null,
                (_, machine) => Refresh(machine))));

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<DigitalInputChangedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show the states of {name}", null,
                (_, machine) => Refresh(machine))));
    }

    /// <summary>
    /// Returns true if the I/O devices differ between two machine states. They are immutable, so unchanged
    /// dictionaries are the same instance.
    /// </summary>
    /// <param name="before">The state before a command, or null if unknown.</param>
    /// <param name="after">The state after the command, or null if unknown.</param>
    /// <returns>True if a device was added, removed or changed, or if either state is unknown.</returns>
    private static bool DevicesChanged(MachineStatePredicted? before, MachineStatePredicted? after) =>
        before is null || after is null || !ReferenceEquals(before.Entities.IoDevices, after.Entities.IoDevices);

    /// <summary>
    /// Reads every shown input device of the machine's current state and its measured state, then updates
    /// <see cref="Inputs"/> on the UI thread: rows are matched by key.
    /// </summary>
    /// <param name="machine">The machine.</param>
    private void Refresh(Machine machine)
    {
        MachineStatePredicted state = machine.CurrentState;
        IReadOnlyDictionary<IoDeviceKey, bool> measured = machine.Measured.DigitalInputs;
        List<InputSnapshot> snapshots = state.Entities.IoDevices.Values
            .Where(device => !device.IsOutput && Filter(device))
            .OrderBy(device => device.Key.Type)
            .ThenBy(device => device.Key.Id)
            .Select(device => new InputSnapshot(device.Key, device.Name, device.Pin.BoardPinName, device.IsDigital,
                measured.TryGetValue(device.Key, out bool active) ? active : null, !state.IsInactive(device.Key)))
            .ToList();

        // Called from the trigger thread, so update the bound collection on the UI thread.
        Helpers.RunOnUiThread(() => Apply(snapshots));
    }

    /// <summary>
    /// Adds, updates and removes rows to match the snapshots. Call on the UI thread.
    /// </summary>
    /// <param name="snapshots">One snapshot per shown input device, in key order.</param>
    private void Apply(IReadOnlyList<InputSnapshot> snapshots)
    {
        for (int i = Inputs.Count - 1; i >= 0; i--)
            if (!snapshots.Any(snapshot => snapshot.Key == Inputs[i].Key))
                Inputs.RemoveAt(i);

        for (int i = 0; i < snapshots.Count; i++)
        {
            InputSnapshot snapshot = snapshots[i];
            InputRowViewModel? row = Inputs.FirstOrDefault(row => row.Key == snapshot.Key);

            if (row is null)
            {
                row = new InputRowViewModel(Engine, MachineId, snapshot.Key, ResultMessageLogger);
                Inputs.Insert(Math.Min(i, Inputs.Count), row);
            }

            row.Update(snapshot, ActiveText, InactiveText);
        }
    }
}
