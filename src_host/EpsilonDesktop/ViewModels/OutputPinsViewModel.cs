using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.Boards;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using System.Collections.ObjectModel;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for <see cref="Views.OutputPinsControl"/>: one <see cref="OutputPinRowViewModel"/> per output pin that
/// can be set live (added with <see cref="EpsilonCore.Commands.SetupCommands.AddPinCommand"/>'s <c>LiveAdjustable</c>
/// flag). Other outputs belong to steppers, heaters and drivers, which refuse to have them overridden.
/// </summary>
public partial class OutputPinsViewModel : ObservableObject
{
    /// <summary>
    /// An output pin's values, read on the trigger thread and shown on the UI thread.
    /// </summary>
    /// <param name="PinId">Id of the pin.</param>
    /// <param name="Name">What the pin is for, such as "FAN1 (LED)".</param>
    /// <param name="BoardPinName">The board's name for the pin, such as "GPIO17".</param>
    /// <param name="IsDigital">True if the pin only takes 0 or 1.</param>
    public record OutputPinSnapshot(uint PinId, string Name, string BoardPinName, bool IsDigital);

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
    /// One row per live adjustable output pin, in id order. Changed only on the UI thread.
    /// </summary>
    public ObservableCollection<OutputPinRowViewModel> Pins { get; } = [];

    /// <summary>
    /// Creates the view model and adds a trigger that refreshes it when a resolved command changes the machine's pins.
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
            Trigger.On<CommandResolvedEvent>("Show output pins",
                (e, _) => PinsChanged(e.Command.InitialMachine, e.Command.ResultantMachine),
                (_, machine) => Refresh(machine))));
    }

    /// <summary>
    /// Returns true if the pins differ between two machine states. They are immutable, so unchanged dictionaries are
    /// the same instance.
    /// </summary>
    /// <param name="before">The state before a command, or null if unknown.</param>
    /// <param name="after">The state after the command, or null if unknown.</param>
    /// <returns>True if a pin was added, removed or changed, or if either state is unknown.</returns>
    private static bool PinsChanged(MachineStatePredicted? before, MachineStatePredicted? after) =>
        before is null || after is null || !ReferenceEquals(before.Entities.Pins, after.Entities.Pins);

    /// <summary>
    /// Reads every live adjustable output pin of the machine's current state, then updates <see cref="Pins"/> on the
    /// UI thread: rows are matched by pin id, so text being typed in a row is kept.
    /// </summary>
    /// <param name="machine">The machine.</param>
    private void Refresh(Machine machine)
    {
        List<OutputPinSnapshot> snapshots = machine.CurrentState.Entities.Pins
            .Where(pair => pair.Value.IsOutput && pair.Value.LiveAdjustable)
            .OrderBy(pair => pair.Key)
            .Select(pair => new OutputPinSnapshot(pair.Key, pair.Value.Name, pair.Value.BoardPinName, pair.Value.IsDigital))
            .ToList();

        // Called from the trigger thread, so update the bound collection on the UI thread.
        Helpers.RunOnUiThread(() => Apply(snapshots));
    }

    /// <summary>
    /// Adds, updates and removes rows to match the snapshots. Call on the UI thread.
    /// </summary>
    /// <param name="snapshots">One snapshot per live adjustable output pin, in id order.</param>
    private void Apply(IReadOnlyList<OutputPinSnapshot> snapshots)
    {
        for (int i = Pins.Count - 1; i >= 0; i--)
            if (!snapshots.Any(snapshot => snapshot.PinId == Pins[i].PinId))
                Pins.RemoveAt(i);

        for (int i = 0; i < snapshots.Count; i++)
        {
            OutputPinSnapshot snapshot = snapshots[i];
            OutputPinRowViewModel? row = Pins.FirstOrDefault(row => row.PinId == snapshot.PinId);

            if (row is null)
            {
                row = new OutputPinRowViewModel(Engine, MachineId, snapshot.PinId, ResultMessageLogger);
                Pins.Insert(Math.Min(i, Pins.Count), row);
            }

            row.Update(snapshot);
        }
    }
}
