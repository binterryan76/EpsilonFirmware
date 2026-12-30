using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Extrusion;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Scripting;
using GenericHelpers;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Windows;
using UnitsNet;
using Trigger = EpsilonCore.Machines.Triggers.Trigger;

namespace EpsilonDesktop.ViewModels;

public partial class JogAxesViewModel : ObservableObject
{
    /// <summary>
    /// The requested speed of a linear jog. Each actuator's maximum speed still limits it (Z is usually slower).
    /// </summary>
    private static readonly Speed JogSpeedLinear = Speed.FromMillimetersPerSecond(20);

    /// <summary>
    /// The requested speed of a rotational jog. Each actuator's maximum speed still limits it.
    /// </summary>
    private static readonly RotationalSpeed JogSpeedRotational = RotationalSpeed.FromDegreesPerSecond(30);

    /// <summary>
    /// The filament speed of an extruder jog: a move of a filament axis alone runs at its requested speed. Slow
    /// enough for a hotend to melt the filament as it is pushed in.
    /// </summary>
    private static readonly Speed JogSpeedExtrusion = Speed.FromMillimetersPerSecond(5);

    /// <summary>
    /// The largest jog that babysteps while the machine is running commands, so a jog distance left at 10 or 100 mm
    /// can't crash the nozzle into a print.
    /// </summary>
    private static readonly Length MaxBabystep = Length.FromMillimeters(1);

    private EpsilonEngine Engine { get; init; }
    private uint MachineId { get; init; }
    private IResultMessageLogger ResultMessageLogger { get; init; }

    [ObservableProperty]
    public partial bool Axis1Enabled { get; private set; } = false;

    [ObservableProperty]
    public partial bool Axis2Enabled { get; private set; } = false;

    [ObservableProperty]
    public partial bool Axis3Enabled { get; private set; } = false;

    [ObservableProperty]
    public partial bool HomeAllEnabled { get; private set; } = false;

    [ObservableProperty]
    public partial AxisLinear? Axis1 { get; private set; } = null;

    [ObservableProperty]
    public partial AxisLinear? Axis2 { get; private set; } = null;

    [ObservableProperty]
    public partial AxisLinear? Axis3 { get; private set; } = null;

    [ObservableProperty]
    public partial Visibility Axis1Visibility { get; private set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility Axis2Visibility { get; private set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility Axis3Visibility { get; private set; } = Visibility.Collapsed;

    /// <summary>
    /// Visibility of the "/" between the names of <see cref="Axis1"/> and <see cref="Axis2"/>: shown only when both
    /// axes are.
    /// </summary>
    [ObservableProperty]
    public partial Visibility AxisSeparatorVisibility { get; private set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility HomeAllVisibility { get; private set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility RotationalDistancesVisibility { get; private set; } = Visibility.Collapsed;

    public ObservableCollection<AxisLinearButtonsViewModel> OtherAxesLinear { get; set; } = [];
    public ObservableCollection<AxisRotationalButtonsViewModel> AllAxesRotational { get; set; } = [];

    /// <summary>
    /// One row per extruder, with buttons that retract and extrude its filament.
    /// </summary>
    public ObservableCollection<ExtruderJogViewModel> Extruders { get; } = [];

    /// <summary>
    /// Visibility of the extruder half of the control: shown only when the machine has an extruder.
    /// </summary>
    [ObservableProperty]
    public partial Visibility ExtrudersVisibility { get; private set; } = Visibility.Collapsed;

    /// <summary>
    /// These are the distances that can be used to move the linear axes. 
    /// </summary>
    public ObservableCollection<Length> DistancesLinear { get; set; }

    /// <summary>
    /// These are the distances that can be used to move the rotational axes. 
    /// </summary>
    public ObservableCollection<Angle> DistancesRotational { get; set; }

    [ObservableProperty]
    public partial Length SelectedDistanceLinear { get; set; }

    [ObservableProperty]
    public partial Angle SelectedDistanceRotational { get; set; }

    /// <summary>
    /// The lengths of filament the extruder buttons can retract or extrude.
    /// </summary>
    public ObservableCollection<Length> DistancesExtrusion { get; }

    /// <summary>
    /// The length of filament the extruder buttons retract or extrude.
    /// </summary>
    [ObservableProperty]
    public partial Length SelectedDistanceExtrusion { get; set; }

    private JogAxesViewModel(
        EpsilonEngine engine,
        uint machineId,
        IResultMessageLogger resultMessageLogger,
        IEnumerable<Length> distancesLinear,
        IEnumerable<Angle> distancesRotational,
        IEnumerable<Length> distancesExtrusion)
    {
        Engine = engine;
        MachineId = machineId;
        DistancesLinear = [with(distancesLinear)];
        DistancesRotational = [with(distancesRotational)];
        DistancesExtrusion = [with(distancesExtrusion)];
        SelectedDistanceLinear = DistancesLinear.First();
        SelectedDistanceRotational = DistancesRotational.First();
        SelectedDistanceExtrusion = DistancesExtrusion.First();
        ResultMessageLogger = resultMessageLogger;
        ReadAllAxes();

        // Rebuild the buttons when axes, kinematics or extruders are added or removed. Effects run on the trigger
        // thread, and ReadAllAxes changes bound properties and collections, so it runs on the UI thread.
        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<CommandResolvedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show jog buttons",
                (e, _) => AxesChanged(e.Command.InitialMachine, e.Command.ResultantMachine),
                (e, _) => Helpers.RunOnUiThread(() => ReadAllAxes(e.Command.ResultantMachine)))));
    }

    /// <summary>
    /// Returns true if an axis, kinematics or extruder was added or removed between two machine states. Kinematics
    /// and extruders count because they decide which axes are extruders' filament axes, which get no jog or home
    /// buttons of their own: an extruder's axis is added before its kinematics and extruder.
    /// </summary>
    /// <param name="before">The state before a command, or null if unknown.</param>
    /// <param name="after">The state after the command, or null if unknown.</param>
    /// <returns>True if the set of axis, kinematics or extruder ids changed, or if either state is unknown.</returns>
    private static bool AxesChanged(MachineStatePredicted? before, MachineStatePredicted? after) =>
        before is null || after is null ||
        !before.Entities.AxesLinear.Keys.ToHashSet().SetEquals(after.Entities.AxesLinear.Keys) ||
        !before.Entities.AxesRotational.Keys.ToHashSet().SetEquals(after.Entities.AxesRotational.Keys) ||
        !before.Entities.Kinematics.Keys.ToHashSet().SetEquals(after.Entities.Kinematics.Keys) ||
        !before.Entities.Extruders.Keys.ToHashSet().SetEquals(after.Entities.Extruders.Keys);

    public static Result<JogAxesViewModel> New(
        EpsilonEngine engine,
        uint machineId,
        IResultMessageLogger resultMessageLogger,
        IEnumerable<Length>? distancesLinear = null,
        IEnumerable<Angle>? distancesRotational = null,
        IEnumerable<Length>? distancesExtrusion = null)
    {
        // Use default distances if none are provided.
        distancesLinear ??=
        [
            Length.FromMillimeters(0.01),
            Length.FromMillimeters(0.1),
            Length.FromMillimeters(1),
            Length.FromMillimeters(10),
            Length.FromMillimeters(100)
        ];

        distancesRotational ??=
        [
            Angle.FromDegrees(0.01),
            Angle.FromDegrees(0.1),
            Angle.FromDegrees(1),
            Angle.FromDegrees(10),
            Angle.FromDegrees(90)
        ];

        distancesExtrusion ??=
        [
            Length.FromMillimeters(1),
            Length.FromMillimeters(5),
            Length.FromMillimeters(10),
            Length.FromMillimeters(50),
            Length.FromMillimeters(100)
        ];

        if (!distancesExtrusion.Any() || distancesExtrusion.Any(q => q.Value <= 0.0))
            return new ArgumentException($"{nameof(distancesExtrusion)} must contain only positive values, and at least one.");

        if (!distancesLinear.Any())
            return new ArgumentException($"{nameof(distancesLinear)} cannot be empty.");

        if (!distancesRotational.Any())
            return new ArgumentException($"{nameof(distancesRotational)} cannot be empty.");

        if (distancesLinear.Any(q => q.Value <= 0.0))
            return new ArgumentException($"{nameof(distancesLinear)} must contain only positive values.");

        if (distancesRotational.Any(q => q.Value <= 0.0))
            return new ArgumentException($"{nameof(distancesRotational)} must contain only positive values.");

        return new JogAxesViewModel(engine, machineId, resultMessageLogger, distancesLinear, distancesRotational,
            distancesExtrusion);
    }

    /// <summary>
    /// Pulls <see cref="SelectedDistanceExtrusion"/> of filament back out of an extruder.
    /// </summary>
    /// <param name="extruder">The extruder's row, or null to do nothing.</param>
    [RelayCommand]
    private void Retract(ExtruderJogViewModel? extruder) => MoveExtruder(extruder, -SelectedDistanceExtrusion);

    /// <summary>
    /// Pushes <see cref="SelectedDistanceExtrusion"/> of filament into an extruder.
    /// </summary>
    /// <param name="extruder">The extruder's row, or null to do nothing.</param>
    [RelayCommand]
    private void Extrude(ExtruderJogViewModel? extruder) => MoveExtruder(extruder, SelectedDistanceExtrusion);

    /// <summary>
    /// Moves an extruder's filament axis alone, relative to where it is, at <see cref="JogSpeedExtrusion"/>. Refused
    /// while the machine is running commands, since the move would only run after all of them.
    /// </summary>
    /// <param name="extruder">The extruder's row, or null to do nothing.</param>
    /// <param name="distance">How much filament to push in (positive) or pull out (negative).</param>
    private void MoveExtruder(ExtruderJogViewModel? extruder, Length distance)
    {
        if (extruder is null)
            return;

        if (Engine.IsRunningCommands(MachineId))
        {
            ResultMessageLogger.Log($"Cannot move extruder '{extruder.Name}' while the machine is running commands: " +
                "the move would only run after all of them.");
            return;
        }

        Result<MoveCommand> move = MoveCommand.New(
            linearPositions: ImmutableDictionary<uint, Length>.Empty.Add(extruder.Extruder.AxisId, distance),
            requestedSpeedLinear: JogSpeedExtrusion,
            absoluteMove: false,
            source: CommandSource.UserInterface);

        if (move.IsError)
        {
            ResultMessageLogger.Log($"Cannot move extruder '{extruder.Name}': {move.Exception.Message}");
            return;
        }

        Engine.EnqueueCommand(MachineId, move.Value);
    }

    [RelayCommand]
    private void MoveAxisForwardLinear(AxisLinear? axis) =>
        MoveAxisLinear(axis, SelectedDistanceLinear);

    [RelayCommand]
    private void MoveAxisBackwardLinear(AxisLinear? axis) =>
        MoveAxisLinear(axis, -SelectedDistanceLinear);

    [RelayCommand]
    private void MoveAxisForwardRotational(AxisRotational? axis) =>
        MoveAxisRotational(axis, SelectedDistanceRotational);

    [RelayCommand]
    private void MoveAxisBackwardRotational(AxisRotational? axis) =>
        MoveAxisRotational(axis, -SelectedDistanceRotational);

    /// <summary>
    /// Jogs a linear axis. While the machine is running commands (a print), a move would only run after all of them,
    /// so the axis is babystepped instead (<see cref="BabystepImmediateCommand"/>, as G-code's <c>M290</c>), if it
    /// drives an actuator of its own (such as Z) and the distance is at most <see cref="MaxBabystep"/>.
    /// </summary>
    /// <param name="axis">The axis, or null to do nothing.</param>
    /// <param name="distance">How far to move it, signed.</param>
    private void MoveAxisLinear(AxisLinear? axis, Length distance)
    {
        if (axis is null)
            return;

        if (Engine.IsRunningCommands(MachineId))
        {
            Babystep(axis, distance);
            return;
        }

        ImmutableDictionary<uint, Length> distances =
            ImmutableDictionary.CreateRange(new Dictionary<uint, Length>
        {
            { axis.Id, distance }
        });

        Result<MoveCommand> move = MoveCommand.New(
            linearPositions: distances,
            requestedSpeedLinear: JogSpeedLinear,
            absoluteMove: false);

        if (move.IsError)
        {
            ResultMessageLogger.Log($"Cannot move: {move.Exception.Message}");
            return;
        }

        Engine.EnqueueCommand(MachineId, move.Value);
    }

    /// <summary>
    /// Babysteps a linear axis that drives an actuator of its own, logging why if it can't.
    /// </summary>
    /// <param name="axis">The axis.</param>
    /// <param name="distance">How far to shift it, signed.</param>
    private void Babystep(AxisLinear axis, Length distance)
    {
        if (Engine.GetMachine(MachineId)?.CurrentState is not { } state)
            return;

        if (state.MotionSystem.CompositeKinematicSystem.FindOwnActuatorLinear(axis.Id) is not { } actuator)
        {
            ResultMessageLogger.Log($"Cannot jog axis '{axis.Name}' while the machine is running commands: it doesn't " +
                "drive an actuator of its own, so it can't be babystepped.");
            return;
        }

        if (distance.Abs() > MaxBabystep)
        {
            ResultMessageLogger.Log($"Cannot babystep axis '{axis.Name}' by {distance} while the machine is running " +
                $"commands: choose a jog distance of at most {MaxBabystep}.");
            return;
        }

        // Sent from the UI thread, so don't block on it.
        Engine.SendImmediateAsync(MachineId, BabystepImmediateCommand.Linear(actuator.Id, distance)).ContinueWith(task =>
        {
            if (task.Result.IsError)
                ResultMessageLogger.Log($"Cannot babystep axis '{axis.Name}': {task.Result.Exception!.Message}");
        }, TaskScheduler.Default);
    }

    private void MoveAxisRotational(AxisRotational? axis, Angle distance)
    {
        if (axis is null)
            return;

        ImmutableDictionary<uint, Angle> distances =
            ImmutableDictionary.CreateRange(new Dictionary<uint, Angle>
        {
            { axis.Id, distance }
        });

        Result<MoveCommand> move = MoveCommand.New(
            rotationalPositions: distances,
            requestedSpeedRotational: JogSpeedRotational,
            absoluteMove: false);

        if (move.IsError)
        {
            ResultMessageLogger.Log($"Cannot move: {move.Exception.Message}");
            return;
        }

        Engine.EnqueueCommand(MachineId, move.Value);
    }

    /// <summary>
    /// Homes <see cref="Axis1"/> (and any axis homed with it, such as the other axis of a SCARA arm).
    /// </summary>
    [RelayCommand]
    public void HomeAxis1() => HomeAxisLinear(Axis1);

    /// <summary>
    /// Homes <see cref="Axis2"/> (and any axis homed with it).
    /// </summary>
    [RelayCommand]
    public void HomeAxis2() => HomeAxisLinear(Axis2);

    /// <summary>
    /// Homes <see cref="Axis3"/> (and any axis homed with it).
    /// </summary>
    [RelayCommand]
    public void HomeAxis3() => HomeAxisLinear(Axis3);

    /// <summary>
    /// Homes every axis that has an endstop, one kinematics after another in the order they were added.
    /// </summary>
    [RelayCommand]
    public void HomeAll() => Home(null);

    /// <summary>
    /// Homes a linear axis (and any axis homed with it).
    /// </summary>
    /// <param name="axis">The axis, or null to do nothing.</param>
    [RelayCommand]
    private void HomeAxisLinear(AxisLinear? axis)
    {
        if (axis is not null)
            Home(axis.Name);
    }

    /// <summary>
    /// Homes a rotational axis (and any axis homed with it).
    /// </summary>
    /// <param name="axis">The axis, or null to do nothing.</param>
    [RelayCommand]
    private void HomeAxisRotational(AxisRotational? axis)
    {
        if (axis is not null)
            Home(axis.Name);
    }

    /// <summary>
    /// Queues a call of the supported homing script (<see cref="SupportedScripts.HOME"/>), or of the machine's own if it
    /// overrides it.
    /// </summary>
    /// <param name="axisName">The axis to home (with any axis homed with it), or null for every axis with an endstop.</param>
    private void Home(string? axisName) =>
        Engine.EnqueueCommand(MachineId, new RunScriptCommand(SupportedScripts.HOME,
            axisName is null ? null : ImmutableDictionary<string, object>.Empty.Add("Axes", axisName),
            CommandSource.UserInterface));

    [RelayCommand]
    public void Axis1Backwards()
    {
        MoveAxisBackwardLinear(Axis1);
    }

    [RelayCommand]
    public void Axis1Forwards()
    {
        MoveAxisForwardLinear(Axis1);
    }

    [RelayCommand]
    public void Axis2Backwards()
    {
        MoveAxisBackwardLinear(Axis2);
    }

    [RelayCommand]
    public void Axis2Forwards()
    {
        MoveAxisForwardLinear(Axis2);
    }

    [RelayCommand]
    public void Axis3Backwards()
    {
        MoveAxisBackwardLinear(Axis3);
    }

    [RelayCommand]
    public void Axis3Forwards()
    {
        MoveAxisForwardLinear(Axis3);
    }

    /// <summary>
    /// This method reads all the non-extrusion axes from the machine and populates 
    /// the axes and axis button view models lists.
    /// </summary>
    /// <param name="machine"></param>
    private void ReadAllAxes(MachineStatePredicted? machine = null)
    {
        Axis1 = null;
        Axis2 = null;
        Axis3 = null;
        OtherAxesLinear.Clear();
        AllAxesRotational.Clear();
        Extruders.Clear();

        machine ??= Engine.GetMachine(MachineId)?.CurrentState;

        if (machine is null)
            return;

        List<AxisLinear> nonExtrusionAxesLinear =
            [.. machine.Entities.AxesLinear.Values.Where(axis => !machine.Entities.IsExtrusionAxis(axis.Id))];

        for (int i = 0; i < nonExtrusionAxesLinear.Count; i++)
        {
            AxisLinear axis = nonExtrusionAxesLinear[i];
            switch (i)
            {
                case 0:
                    Axis1 = axis;
                    break;
                case 1:
                    Axis2 = axis;
                    break;
                case 2:
                    Axis3 = axis;
                    break;
                default:
                    OtherAxesLinear.Add(new AxisLinearButtonsViewModel(axis, !DisableAllButtonsFlag));
                    break;
            }
        }

        List<AxisRotational> nonExtrusionAxesRotational =
            [.. machine.Entities.AxesRotational.Values];

        for (int i = 0; i < nonExtrusionAxesRotational.Count; i++)
            AllAxesRotational.Add(new AxisRotationalButtonsViewModel(nonExtrusionAxesRotational[i], !DisableAllButtonsFlag));

        foreach (Extruder extruder in machine.Entities.Extruders.Values.OrderBy(extruder => extruder.Id))
            Extruders.Add(new ExtruderJogViewModel(extruder, !DisableAllButtonsFlag));

        SetButtonEnabledAndVisibility();
    }


    /// <summary>
    /// Flag is set to true during printing so that the user can't jog axes while the machine is moving.
    /// </summary>
    private bool DisableAllButtonsFlag { get; set; } = false;
    public void DisableAllButtons()
    {
        DisableAllButtonsFlag = true;
        SetButtonEnabledAndVisibility();
    }

    public void CancelDisableAllButtons()
    {
        DisableAllButtonsFlag = false;
        SetButtonEnabledAndVisibility();
    }

    /// <summary>
    /// This sets the visibility and enabled state of the buttons based on the presence of axes. 
    /// If an axis is present, its corresponding buttons are enabled and visible.
    /// Otherwise, they are disabled and hidden. 
    /// </summary>
    private void SetButtonEnabledAndVisibility()
    {
        // First set the visibility of the axes based on whether they are null or not.
        Axis1Visibility = Axis1 is not null ? Visibility.Visible : Visibility.Collapsed;
        Axis2Visibility = Axis2 is not null ? Visibility.Visible : Visibility.Collapsed;
        Axis3Visibility = Axis3 is not null ? Visibility.Visible : Visibility.Collapsed;
        AxisSeparatorVisibility = Axis1 is not null && Axis2 is not null ? Visibility.Visible : Visibility.Collapsed;
        ExtrudersVisibility = Extruders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RotationalDistancesVisibility = AllAxesRotational.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Axis1 is the first linear axis to be set so that is all we need to check to determine if a linear axis is present.
        bool atLeastOneLinearAxisPresent = Axis1 is not null;
        bool atLeastOneRotationalAxisPresent = AllAxesRotational.Count > 0;
        bool atLeastOneAxisPresent = atLeastOneLinearAxisPresent || atLeastOneRotationalAxisPresent;

        // One axis must exist to home all.
        HomeAllVisibility = atLeastOneAxisPresent ? Visibility.Visible : Visibility.Collapsed;

        // If the DisableAllButtonsFlag is set, disable all buttons and return early.
        if (DisableAllButtonsFlag)
        {
            Axis1Enabled = false;
            Axis2Enabled = false;
            Axis3Enabled = false;
            HomeAllEnabled = false;

            foreach (AxisLinearButtonsViewModel linearAxisButtons in OtherAxesLinear)
                linearAxisButtons.ButtonsEnabled = false;

            foreach (AxisRotationalButtonsViewModel rotationalAxisButtons in AllAxesRotational)
                rotationalAxisButtons.ButtonsEnabled = false;

            foreach (ExtruderJogViewModel extruder in Extruders)
                extruder.ButtonsEnabled = false;

            return;
        }

        Axis1Enabled = Axis1 is not null;
        Axis2Enabled = Axis2 is not null;
        Axis3Enabled = Axis3 is not null;

        // Axes will never be null so enable all buttons for the other axes.
        foreach (AxisLinearButtonsViewModel linearAxisButtons in OtherAxesLinear)
            linearAxisButtons.ButtonsEnabled = true;

        foreach (AxisRotationalButtonsViewModel rotationalAxisButtons in AllAxesRotational)
            rotationalAxisButtons.ButtonsEnabled = true;

        foreach (ExtruderJogViewModel extruder in Extruders)
            extruder.ButtonsEnabled = true;

        HomeAllEnabled = ShouldEnableHomeAll();

        bool ShouldEnableHomeAll()
        {
            if (Axis1 is not null && !Axis1Enabled)
                return false;

            if (Axis2 is not null && !Axis2Enabled)
                return false;

            if (Axis3 is not null && !Axis3Enabled)
                return false;

            if (OtherAxesLinear.Any(axisButtons => !axisButtons.ButtonsEnabled))
                return false;

            if (AllAxesRotational.Any(axisButtons => !axisButtons.ButtonsEnabled))
                return false;

            return true;
        }
    }
}