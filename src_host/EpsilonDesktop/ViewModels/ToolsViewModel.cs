using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using System.Collections.ObjectModel;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for <see cref="Views.ToolsControl"/>: the active tool, a <see cref="ToolButtonViewModel"/> per tool (in
/// order of tool number) and one for none, marking inactive tools (whose buttons still work: the tool change hooks
/// reattach them). Refreshed by triggers when a resolved command changes the tools, when the active tool changes
/// (<see cref="ActiveToolChangedEvent"/>) and when entities become inactive or active again
/// (<see cref="EntitiesActivityChangedEvent"/>).
/// </summary>
public partial class ToolsViewModel : ObservableObject
{
    /// <summary>
    /// A tool's values, read on the trigger thread and shown on the UI thread.
    /// </summary>
    /// <param name="Key">The tool's key.</param>
    /// <param name="Label">Its button's text, such as "T1 Right".</param>
    public record ToolSnapshot(ToolKey Key, string Label);

    /// <summary>
    /// The engine running the machine.
    /// </summary>
    private EpsilonEngine Engine { get; init; }

    /// <summary>
    /// Id of the machine queue shown.
    /// </summary>
    private uint MachineId { get; init; }

    /// <summary>
    /// One button per tool, in order of tool number. Changed only on the UI thread.
    /// </summary>
    public ObservableCollection<ToolButtonViewModel> Tools { get; } = [];

    /// <summary>
    /// The button that puts the tool away (<c>T-1</c>).
    /// </summary>
    public ToolButtonViewModel NoTool { get; }

    /// <summary>
    /// The active tool, such as "Active: T1 Right", or "Active: none".
    /// </summary>
    [ObservableProperty]
    public partial string ActiveToolText { get; private set; } = "Active: none";

    /// <summary>
    /// Creates the view model and adds the triggers that refresh it.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    public ToolsViewModel(EpsilonEngine engine, uint machineId)
    {
        Engine = engine;
        MachineId = machineId;
        NoTool = new ToolButtonViewModel(engine, machineId, null);
        NoTool.Update("None", isActive: true);

        if (engine.GetMachine(machineId) is { } machine)
            Refresh(machine.CurrentState);

        engine.EnqueueCommands(machineId,
        [
            new AddTriggerCommand(Trigger.On<CommandResolvedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show tools",
                (e, _) => e.Command.InitialMachine is null || e.Command.ResultantMachine is null ||
                    !ReferenceEquals(e.Command.InitialMachine.Entities.Tools, e.Command.ResultantMachine.Entities.Tools),
                (_, machine) => Refresh(machine.CurrentState))),
            new AddTriggerCommand(Trigger.On<ActiveToolChangedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show the active tool", null,
                (_, machine) => Refresh(machine.CurrentState))),
            new AddTriggerCommand(Trigger.On<EntitiesActivityChangedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show inactive tools", null,
                (_, machine) => Refresh(machine.CurrentState))),
        ]);
    }

    /// <summary>
    /// Reads the tools and the active tool from a machine state, then updates the buttons on the UI thread: buttons
    /// are matched by tool, so they are kept.
    /// </summary>
    /// <param name="state">The machine's current state.</param>
    private void Refresh(MachineStatePredicted state)
    {
        List<ToolSnapshot> snapshots = [.. state.Entities.Tools.Values
            .OrderBy(tool => tool.Id)
            .Select(tool => new ToolSnapshot(new ToolKey(tool.Id),
                $"T{tool.Id} {tool.Name}{(state.IsInactive(new ToolKey(tool.Id)) ? " (inactive)" : "")}"))];
        ToolKey? active = state.ActiveToolId;
        string activeText = active is ToolKey key
            ? $"Active: {snapshots.FirstOrDefault(snapshot => snapshot.Key == key)?.Label ?? $"T{key.Id} (not added)"}"
            : "Active: none";

        // Called from the trigger thread, so update the bound collection on the UI thread.
        Helpers.RunOnUiThread(() => Apply(snapshots, active, activeText));
    }

    /// <summary>
    /// Adds, updates and removes buttons to match the snapshots. Call on the UI thread.
    /// </summary>
    /// <param name="snapshots">One snapshot per tool, in order of tool number.</param>
    /// <param name="active">The active tool, or null for none.</param>
    /// <param name="activeText">The text of <see cref="ActiveToolText"/>.</param>
    private void Apply(IReadOnlyList<ToolSnapshot> snapshots, ToolKey? active, string activeText)
    {
        for (int i = Tools.Count - 1; i >= 0; i--)
            if (!snapshots.Any(snapshot => snapshot.Key == Tools[i].Tool))
                Tools.RemoveAt(i);

        for (int i = 0; i < snapshots.Count; i++)
        {
            ToolSnapshot snapshot = snapshots[i];
            ToolButtonViewModel? button = Tools.FirstOrDefault(button => button.Tool == snapshot.Key);
            if (button is null)
            {
                button = new ToolButtonViewModel(Engine, MachineId, snapshot.Key);
                Tools.Insert(Math.Min(i, Tools.Count), button);
            }
            button.Update(snapshot.Label, snapshot.Key == active);
        }

        NoTool.Update("None", active is null);
        ActiveToolText = activeText;
    }
}
