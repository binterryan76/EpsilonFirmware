using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using System.Collections.ObjectModel;
using System.Globalization;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for <see cref="Views.TriggersControl"/>: one <see cref="TriggerRow"/> per trigger on the machine
/// (<see cref="MachineStatePredicted.Triggers"/>), the desktop's own included, with its name and what fires it.
/// </summary>
public partial class TriggersViewModel : ObservableObject
{
    /// <summary>
    /// A trigger as shown.
    /// </summary>
    /// <param name="Id">Its id, the order it was added in.</param>
    /// <param name="Name">Its name, such as "UI - Show machine status" for one of the desktop's own.</param>
    /// <param name="TypeText">What fires it, such as "StatusChanged event", "Timer, every 1 s" or
    /// "FaultDetected event, once", marked "(disabled)" while it is disabled.</param>
    public record TriggerRow(uint Id, string Name, string TypeText);

    /// <summary>
    /// One row per trigger, in the order they were added. Changed only on the UI thread.
    /// </summary>
    public ObservableCollection<TriggerRow> Triggers { get; } = [];

    /// <summary>
    /// Creates the view model and adds a trigger (which it also lists) that refreshes it when a resolved command adds,
    /// removes, enables or disables a trigger.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    public TriggersViewModel(EpsilonEngine engine, uint machineId)
    {
        if (engine.GetMachine(machineId) is { } machine)
            Refresh(machine);

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<CommandResolvedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show triggers",
                (e, _) => TriggersChanged(e.Command.InitialMachine, e.Command.ResultantMachine),
                (_, machine) => Refresh(machine))));
    }

    /// <summary>
    /// Returns true if the triggers differ between two machine states. They are immutable, so unchanged dictionaries
    /// are the same instance.
    /// </summary>
    /// <param name="before">The state before a command, or null if unknown.</param>
    /// <param name="after">The state after the command, or null if unknown.</param>
    /// <returns>True if a trigger was added, removed or changed, or if either state is unknown.</returns>
    private static bool TriggersChanged(MachineStatePredicted? before, MachineStatePredicted? after) =>
        before is null || after is null || !ReferenceEquals(before.Triggers, after.Triggers);

    /// <summary>
    /// Reads the machine's triggers, then replaces <see cref="Triggers"/> on the UI thread.
    /// </summary>
    /// <param name="machine">The machine.</param>
    private void Refresh(Machine machine)
    {
        List<TriggerRow> rows = [.. machine.CurrentState.Triggers.Values
            .OrderBy(trigger => trigger.Id)
            .Select(trigger => new TriggerRow(trigger.Id, trigger.Name, DescribeType(trigger)))];

        // Called from the trigger thread, so update the bound collection on the UI thread.
        Helpers.RunOnUiThread(() =>
        {
            Triggers.Clear();
            foreach (TriggerRow row in rows)
                Triggers.Add(row);
        });
    }

    /// <summary>
    /// Describes what fires a trigger.
    /// </summary>
    /// <param name="trigger">The trigger.</param>
    /// <returns>The event it listens for without the "Event" suffix, or its timer's period, then its mode unless it
    /// fires every time, and "(disabled)" while disabled: such as "CommandResolved event", "Timer, every 1 s" or
    /// "FaultDetected event, once (disabled)".</returns>
    private static string DescribeType(Trigger trigger)
    {
        string type = trigger.Period is { } period
            ? $"Timer, every {period.ToString(CultureInfo.CurrentCulture)}"
            : $"{TrimSuffix(trigger.EventType.Name, "Event")} event";
        string mode = trigger.Mode switch
        {
            TriggerMode.Once => ", once",
            TriggerMode.OnRisingEdge => ", when it becomes true",
            _ => "",
        };
        return trigger.Enabled ? type + mode : $"{type}{mode} (disabled)";
    }

    /// <summary>
    /// Removes a suffix from a name if it ends with it.
    /// </summary>
    /// <param name="name">The name, such as "StatusChangedEvent".</param>
    /// <param name="suffix">The suffix, such as "Event".</param>
    /// <returns>The name without the suffix, such as "StatusChanged", or the name itself if it doesn't end with it or is
    /// only the suffix.</returns>
    private static string TrimSuffix(string name, string suffix) =>
        name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;
}
