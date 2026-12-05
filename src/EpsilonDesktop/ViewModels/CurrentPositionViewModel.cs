using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using EpsilonCore.Motion.Axis;
using System.Collections.ObjectModel;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for <see cref="Views.CurrentPositionControl"/>: lists each axis and its position.
/// </summary>
public partial class CurrentPositionViewModel : ObservableObject
{
    /// <summary>
    /// One row of the position list.
    /// </summary>
    public struct AxisPositionData(string axisName = "", string currentPosition = "", string distanceToGo = "")
    {
        /// <summary>
        /// Name of the axis.
        /// </summary>
        public string AxisName { get; set; } = axisName;
        /// <summary>
        /// The axis position in display units, or a message if it isn't homed.
        /// </summary>
        public string CurrentPosition { get; set; } = currentPosition;
        /// <summary>
        /// Distance left to the latest queued position. Not filled in yet.
        /// </summary>
        public string DistanceToGo { get; set; } = distanceToGo;
    }

    private const string NOT_HOMED_TEXT = "Not homed";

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
    /// One row per non-extrusion axis.
    /// </summary>
    public ObservableCollection<AxisPositionData> PositionData { get; } = [];

    /// <summary>
    /// Creates the view model and adds a trigger that refreshes it whenever a resolved command changes an axis,
    /// for example adding an axis or moving.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public CurrentPositionViewModel(
        EpsilonEngine engine,
        uint machineId,
        IResultMessageLogger resultMessageLogger)
    {
        Engine = engine;
        MachineId = machineId;
        ResultMessageLogger = resultMessageLogger;
        ReadAllAxes();
        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<CommandResolvedEvent>("Show axis positions",
                (e, _) => AxesChanged(e.Command.InitialMachine, e.Command.ResultantMachine),
                (e, _) => ReadAllAxes(e.Command.ResultantMachine))));
    }

    /// <summary>
    /// Returns true if any axis differs between two machine states.
    /// Axes are immutable, so unchanged axis dictionaries are the same instance.
    /// </summary>
    /// <param name="before">The state before a command, or null if unknown.</param>
    /// <param name="after">The state after the command, or null if unknown.</param>
    /// <returns>True if an axis was added, removed or changed, or if either state is unknown.</returns>
    private static bool AxesChanged(MachineStatePredicted? before, MachineStatePredicted? after) =>
        before is null || after is null ||
        !ReferenceEquals(before.Entities.AxesLinear, after.Entities.AxesLinear) ||
        !ReferenceEquals(before.Entities.AxesRotational, after.Entities.AxesRotational);

    /// <summary>
    /// Rebuilds <see cref="PositionData"/> from the axes of the given machine,
    /// or from the engine's current machine if none is given.
    /// </summary>
    /// <param name="machine">Machine whose boards are searched.</param>
    private void ReadAllAxes(MachineStatePredicted? machine = null)
    {
        machine ??= Engine.GetMachine(MachineId)?.CurrentState;

        if (machine is null)
            return;

        List<AxisPositionData> rows = [];

        foreach (AxisLinear axis in machine.Entities.AxesLinear.Values.Where(axis => !axis.IsExtrusionAxis))
            rows.Add(new AxisPositionData(
                axis.Name,
                axis.Pos?.ToUnit(machine.DisplayUnits.LengthUnitDisplay).ToString() ?? NOT_HOMED_TEXT));

        foreach (AxisRotational axis in machine.Entities.AxesRotational.Values.Where(axis => !axis.IsExtrusionAxis))
            rows.Add(new AxisPositionData(
                axis.Name,
                axis.Pos?.ToUnit(machine.DisplayUnits.AngleUnitDisplay).ToString() ?? NOT_HOMED_TEXT));

        // Called from the trigger thread, so update the bound collection on the UI thread.
        Helpers.RunOnUiThread(() =>
        {
            PositionData.Clear();
            foreach (AxisPositionData row in rows)
                PositionData.Add(row);
        });
    }
}
