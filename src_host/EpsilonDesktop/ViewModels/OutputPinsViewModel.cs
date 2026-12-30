using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.IoDevices;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using System.Collections.ObjectModel;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for <see cref="Views.OutputPinsControl"/>: one <see cref="OutputPinRowViewModel"/> per output
/// <see cref="IoDevice"/> (fans, LEDs and so on) that can be set live (its pin added with
/// <see cref="EpsilonCore.Commands.SetupCommands.AddPinCommand"/>'s <c>LiveAdjustable</c> flag). Other outputs belong
/// to steppers, heaters and drivers, which aren't I/O devices.
/// </summary>
public partial class OutputPinsViewModel : ObservableObject
{
    /// <summary>
    /// An output device's values, read on the trigger thread and shown on the UI thread.
    /// </summary>
    /// <param name="Key">The device's key, such as fan 0.</param>
    /// <param name="Name">The device's name, such as "Hotend Fan".</param>
    /// <param name="BoardPinName">The board's name for its pin, such as "GPIO17".</param>
    /// <param name="IsDigital">True if the device only takes 0 or 1.</param>
    /// <param name="IsActive">False if the device is inactive (its board detached, say), so it can't be set.</param>
    /// <param name="Value">The value it was last set to, from 0 to 1 (<see cref="MachineStateMeasured.OutputValues"/>),
    /// or null if it hasn't been set since its board was reset.</param>
    public record OutputPinSnapshot(IoDeviceKey Key, string Name, string BoardPinName, bool IsDigital, bool IsActive, double? Value);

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
    /// One row per live adjustable output device, in key order. Changed only on the UI thread.
    /// </summary>
    public ObservableCollection<OutputPinRowViewModel> Pins { get; } = [];

    /// <summary>
    /// Creates the view model and adds triggers that refresh it when a resolved command changes the machine's I/O
    /// devices, when entities become inactive or active again, and when an output is set.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public OutputPinsViewModel(EpsilonEngine engine, uint machineId, IResultMessageLogger resultMessageLogger)
    {
        Engine = engine;
        MachineId = machineId;
        ResultMessageLogger = resultMessageLogger;

        if (engine.GetMachine(machineId) is { } machine)
            Refresh(machine);

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<CommandResolvedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show outputs",
                (e, _) => PinsChanged(e.Command.InitialMachine, e.Command.ResultantMachine),
                (_, machine) => Refresh(machine))));

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<EntitiesActivityChangedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show inactive outputs", null,
                (_, machine) => Refresh(machine))));

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<OutputSetEvent>($"{Constants.UI_TRIGGER_PREFIX}Show output values", null,
                (_, machine) => Refresh(machine))));
    }

    /// <summary>
    /// Returns true if the I/O devices differ between two machine states. They are immutable, so unchanged
    /// dictionaries are the same instance.
    /// </summary>
    /// <param name="before">The state before a command, or null if unknown.</param>
    /// <param name="after">The state after the command, or null if unknown.</param>
    /// <returns>True if a device was added, removed or changed, or if either state is unknown.</returns>
    private static bool PinsChanged(MachineStatePredicted? before, MachineStatePredicted? after) =>
        before is null || after is null || !ReferenceEquals(before.Entities.IoDevices, after.Entities.IoDevices);

    /// <summary>
    /// Reads every live adjustable output device of the machine's current state, then updates <see cref="Pins"/> on
    /// the UI thread: rows are matched by key, so text being typed in a row is kept.
    /// </summary>
    /// <param name="machine">The machine.</param>
    private void Refresh(Machine machine)
    {
        MachineStatePredicted state = machine.CurrentState;
        IReadOnlyDictionary<IoDeviceKey, double> values = machine.Measured.OutputValues;
        List<OutputPinSnapshot> snapshots = state.Entities.IoDevices.Values
            .Where(device => device.IsOutput && device.Pin.LiveAdjustable)
            .OrderBy(device => device.Key.Type)
            .ThenBy(device => device.Key.Id)
            .Select(device => new OutputPinSnapshot(device.Key, device.Name, device.Pin.BoardPinName, device.IsDigital,
                !state.IsInactive(device.Key), values.TryGetValue(device.Key, out double value) ? value : null))
            .ToList();

        // Called from the trigger thread, so update the bound collection on the UI thread.
        Helpers.RunOnUiThread(() => Apply(snapshots));
    }

    /// <summary>
    /// Adds, updates and removes rows to match the snapshots. Call on the UI thread.
    /// </summary>
    /// <param name="snapshots">One snapshot per live adjustable output device, in key order.</param>
    private void Apply(IReadOnlyList<OutputPinSnapshot> snapshots)
    {
        for (int i = Pins.Count - 1; i >= 0; i--)
            if (!snapshots.Any(snapshot => snapshot.Key == Pins[i].Key))
                Pins.RemoveAt(i);

        for (int i = 0; i < snapshots.Count; i++)
        {
            OutputPinSnapshot snapshot = snapshots[i];
            OutputPinRowViewModel? row = Pins.FirstOrDefault(row => row.Key == snapshot.Key);

            if (row is null)
            {
                row = new OutputPinRowViewModel(Engine, MachineId, snapshot.Key, ResultMessageLogger);
                Pins.Insert(Math.Min(i, Pins.Count), row);
            }

            row.Update(snapshot);
        }
    }
}
