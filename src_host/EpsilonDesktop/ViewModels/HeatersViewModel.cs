using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using EpsilonCore.Thermal;
using System.Collections.ObjectModel;
using UnitsNet;
using UnitsNet.Units;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for <see cref="Views.HeatersControl"/>: one <see cref="HeaterRowViewModel"/> per temperature controller.
/// </summary>
public partial class HeatersViewModel : ObservableObject
{
    /// <summary>
    /// A temperature controller's values, read on the trigger thread and shown on the UI thread.
    /// </summary>
    /// <param name="ControllerId">Id of the temperature controller.</param>
    /// <param name="Name">Name of the temperature controller.</param>
    /// <param name="Target">The target, or null if the heater is off.</param>
    /// <param name="Temperature">The last reported temperature, or null before the first report.</param>
    /// <param name="Power">The last reported power from 0 to 1, or null before the first report.</param>
    /// <param name="MaxTargetTemp">The highest target the controller accepts.</param>
    /// <param name="DisplayUnit">The unit temperatures are shown in.</param>
    /// <param name="IsActive">False if the controller is inactive (its board detached, say), so it can't be set.</param>
    public record HeaterSnapshot(
        uint ControllerId,
        string Name,
        Temperature? Target,
        Temperature? Temperature,
        double? Power,
        Temperature MaxTargetTemp,
        TemperatureUnit DisplayUnit,
        bool IsActive);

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
    /// One row per temperature controller, in id order. Changed only on the UI thread.
    /// </summary>
    public ObservableCollection<HeaterRowViewModel> Heaters { get; } = [];

    /// <summary>
    /// Creates the view model and adds triggers that refresh it when a resolved command changes a temperature
    /// controller or heater, when entities become inactive or active again, and whenever a board reports temperatures.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public HeatersViewModel(EpsilonEngine engine, uint machineId, IResultMessageLogger resultMessageLogger)
    {
        Engine = engine;
        MachineId = machineId;
        ResultMessageLogger = resultMessageLogger;

        if (engine.GetMachine(machineId) is { } machine)
            Refresh(machine);

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<CommandResolvedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show heaters",
                (e, _) => HeatersChanged(e.Command.InitialMachine, e.Command.ResultantMachine),
                (_, machine) => Refresh(machine))));

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<EntitiesActivityChangedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show inactive heaters", null,
                (_, machine) => Refresh(machine))));

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<TemperaturesMeasuredEvent>($"{Constants.UI_TRIGGER_PREFIX}Show heater temperatures", null,
                (_, machine) => Refresh(machine))));
    }

    /// <summary>
    /// Returns true if a temperature controller or heater differs between two machine states.
    /// They are immutable, so unchanged dictionaries are the same instance.
    /// </summary>
    /// <param name="before">The state before a command, or null if unknown.</param>
    /// <param name="after">The state after the command, or null if unknown.</param>
    /// <returns>True if a controller or heater was added, removed or changed, or if either state is unknown.</returns>
    private static bool HeatersChanged(MachineStatePredicted? before, MachineStatePredicted? after) =>
        before is null || after is null ||
        !ReferenceEquals(before.Entities.TempControllers, after.Entities.TempControllers) ||
        !ReferenceEquals(before.Entities.Heaters, after.Entities.Heaters);

    /// <summary>
    /// Reads every temperature controller of the machine's current state with its last readings, then updates
    /// <see cref="Heaters"/> on the UI thread: rows are matched by controller id, so text being typed in a row is kept.
    /// </summary>
    /// <param name="machine">The machine.</param>
    private void Refresh(Machine machine)
    {
        MachineStatePredicted state = machine.CurrentState;
        TemperatureUnit unit = state.DisplayUnits.TemperatureUnitDisplay;
        List<HeaterSnapshot> snapshots = [];

        foreach ((uint id, TempController controller) in state.Entities.TempControllers.OrderBy(pair => pair.Key))
        {
            bool on = state.Entities.Heaters.TryGetValue(controller.HeaterId, out Heater? heater) && heater.Activated;
            Temperature? temperature = machine.Measured.Temperatures.TryGetValue(controller.ThermometerId, out Temperature measured)
                ? measured
                : null;
            double? power = machine.Measured.HeaterPowers.TryGetValue(id, out double reported) ? reported : null;

            snapshots.Add(new HeaterSnapshot(
                id, controller.Name, on ? controller.TargetTemp : null, temperature, power, controller.MaxTargetTemp, unit,
                !state.IsInactive(new TempControllerKey(id))));
        }

        // Called from the trigger thread, so update the bound collection on the UI thread.
        Helpers.RunOnUiThread(() => Apply(snapshots));
    }

    /// <summary>
    /// Adds, updates and removes rows to match the snapshots. Call on the UI thread.
    /// </summary>
    /// <param name="snapshots">One snapshot per temperature controller, in id order.</param>
    private void Apply(IReadOnlyList<HeaterSnapshot> snapshots)
    {
        for (int i = Heaters.Count - 1; i >= 0; i--)
            if (!snapshots.Any(snapshot => snapshot.ControllerId == Heaters[i].ControllerId))
                Heaters.RemoveAt(i);

        for (int i = 0; i < snapshots.Count; i++)
        {
            HeaterSnapshot snapshot = snapshots[i];
            HeaterRowViewModel? row = Heaters.FirstOrDefault(row => row.ControllerId == snapshot.ControllerId);

            if (row is null)
            {
                row = new HeaterRowViewModel(Engine, MachineId, snapshot.ControllerId, ResultMessageLogger);
                Heaters.Insert(Math.Min(i, Heaters.Count), row);
            }

            row.Update(snapshot);
        }
    }
}
