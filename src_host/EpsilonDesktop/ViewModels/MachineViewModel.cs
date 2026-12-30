using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using EpsilonScripting;
using GenericHelpers;
using System.Collections.ObjectModel;
using UnitsNet;

namespace EpsilonDesktop.ViewModels;

public partial class MachineViewModel : ObservableObject
{
    /// <summary>
    /// The engine running the machine.
    /// </summary>
    private EpsilonEngine Engine { get; init; }

    /// <summary>
    /// Id of the machine queue shown.
    /// </summary>
    public uint MachineId { get; private init; }

    /// <summary>
    /// Logger for messages to the user.
    /// </summary>
    private IResultMessageLogger ResultMessageLogger { get; init; }

    /// <summary>
    /// View model of the status control: status, pause, resume, speed and extrusion.
    /// </summary>
    [ObservableProperty]
    public partial StatusViewModel StatusViewModel { get; set; }

    [ObservableProperty]
    public partial MachineStatePredicted CurrentMachine { get; set; }

    [ObservableProperty]
    public partial JogAxesViewModel JogAxesViewModel { get; set; }

    [ObservableProperty]
    public partial CurrentPositionViewModel CurrentPositionViewModel { get; set; }

    /// <summary>
    /// View model of the heaters control.
    /// </summary>
    [ObservableProperty]
    public partial HeatersViewModel HeatersViewModel { get; set; }

    /// <summary>
    /// View model of the output pins control.
    /// </summary>
    [ObservableProperty]
    public partial OutputPinsViewModel OutputPinsViewModel { get; set; }

    /// <summary>
    /// View model of the endstops control: the machine's endstop and Z probe inputs.
    /// </summary>
    [ObservableProperty]
    public partial InputsViewModel EndstopsViewModel { get; set; }

    /// <summary>
    /// View model of the inputs control: every input device that isn't an endstop or a Z probe.
    /// </summary>
    [ObservableProperty]
    public partial InputsViewModel InputsViewModel { get; set; }

    /// <summary>
    /// View model of the scripts control: registered scripts and macros.
    /// </summary>
    [ObservableProperty]
    public partial ScriptsViewModel ScriptsViewModel { get; set; }

    /// <summary>
    /// View model of the triggers control.
    /// </summary>
    [ObservableProperty]
    public partial TriggersViewModel TriggersViewModel { get; set; }

    /// <summary>
    /// View model of the tools control.
    /// </summary>
    [ObservableProperty]
    public partial ToolsViewModel ToolsViewModel { get; set; }

    // Don't mark as static or partial.
    public ObservableCollection<AxisLinearButtonsViewModel> ExampleList { get; set; } = [];

    /// <summary>
    /// Creates the view model for a machine queue and the view models of its controls.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    /// <param name="scriptRunner">Compiles the C# scripts registered from the scripts control.</param>
    /// <param name="jogDistancesLinear">Distances the linear jog buttons can move, or null for the defaults.</param>
    /// <param name="jogDistancesRotational">Distances the rotational jog buttons can move, or null for the defaults.</param>
    /// <returns>The view model, or an error if the machine queue doesn't exist.</returns>
    public static Result<MachineViewModel> New(
        EpsilonEngine engine,
        uint machineId,
        IResultMessageLogger resultMessageLogger,
        ScriptRunner scriptRunner,
        IEnumerable<Length>? jogDistancesLinear = null,
        IEnumerable<Angle>? jogDistancesRotational = null)
    {
        // Validate that machine exists.
        MachineStatePredicted? machine = engine.GetMachine(machineId)?.CurrentState;

        if (machine is null)
            return new ArgumentException($"CurrentMachine {machineId} doesn't exist in engine.");

        Result<JogAxesViewModel> jogAxisViewModel = JogAxesViewModel.New(
            engine,
            machineId,
            resultMessageLogger,
            jogDistancesLinear,
            jogDistancesRotational);

        if (jogAxisViewModel.IsError)
            return jogAxisViewModel.Exception;

        CurrentPositionViewModel currentPositionViewModel = new(engine, machineId, resultMessageLogger);
        HeatersViewModel heatersViewModel = new(engine, machineId, resultMessageLogger);
        OutputPinsViewModel outputPinsViewModel = new(engine, machineId, resultMessageLogger);
        InputsViewModel endstopsViewModel = new(engine, machineId, resultMessageLogger, "endstops",
            IsHomingInput, "Triggered", "Not triggered");
        InputsViewModel inputsViewModel = new(engine, machineId, resultMessageLogger, "inputs",
            device => !IsHomingInput(device), "Active", "Inactive");
        ToolsViewModel toolsViewModel = new(engine, machineId);
        ScriptsViewModel scriptsViewModel = new(engine, machineId, scriptRunner, resultMessageLogger);

        return new MachineViewModel(engine, machineId, machine, resultMessageLogger, jogAxisViewModel.Value,
            currentPositionViewModel, heatersViewModel, outputPinsViewModel, endstopsViewModel, inputsViewModel,
            toolsViewModel, scriptsViewModel);
    }

    /// <summary>
    /// Returns true for an input that endstops and Z probes read (<see cref="IoDeviceType.Endstop"/> or
    /// <see cref="IoDeviceType.ZProbe"/>), which the endstops control shows instead of the inputs control.
    /// </summary>
    /// <param name="device">The device.</param>
    /// <returns>True if the device is an endstop or Z probe input.</returns>
    private static bool IsHomingInput(IoDevice device) => device.Key.Type is IoDeviceType.Endstop or IoDeviceType.ZProbe;

    /// <summary>
    /// Creates the view model. Use <see cref="New"/>.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="currentMachine">The machine after the last resolved command.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    /// <param name="jogAxisViewModel">View model of the jog axes control.</param>
    /// <param name="currentPositionViewModel">View model of the current position control.</param>
    /// <param name="heatersViewModel">View model of the heaters control.</param>
    /// <param name="outputPinsViewModel">View model of the output pins control.</param>
    /// <param name="endstopsViewModel">View model of the endstops control.</param>
    /// <param name="inputsViewModel">View model of the inputs control.</param>
    /// <param name="toolsViewModel">View model of the tools control.</param>
    /// <param name="scriptsViewModel">View model of the scripts control.</param>
    private MachineViewModel(
        EpsilonEngine engine,
        uint machineId,
        MachineStatePredicted currentMachine,
        IResultMessageLogger resultMessageLogger,
        JogAxesViewModel jogAxisViewModel,
        CurrentPositionViewModel currentPositionViewModel,
        HeatersViewModel heatersViewModel,
        OutputPinsViewModel outputPinsViewModel,
        InputsViewModel endstopsViewModel,
        InputsViewModel inputsViewModel,
        ToolsViewModel toolsViewModel,
        ScriptsViewModel scriptsViewModel)
    {
        ScriptsViewModel = scriptsViewModel;
        TriggersViewModel = new TriggersViewModel(engine, machineId);
        EndstopsViewModel = endstopsViewModel;
        InputsViewModel = inputsViewModel;
        ToolsViewModel = toolsViewModel;
        HeatersViewModel = heatersViewModel;
        OutputPinsViewModel = outputPinsViewModel;
        Engine = engine;
        MachineId = machineId;
        CurrentMachine = currentMachine;
        ResultMessageLogger = resultMessageLogger;
        JogAxesViewModel = jogAxisViewModel;
        CurrentPositionViewModel = currentPositionViewModel;
        StatusViewModel = new StatusViewModel(engine, machineId, resultMessageLogger);
    }

    /// <summary>
    /// Sends an emergency stop to the machine.
    /// </summary>
    [RelayCommand]
    public void EmergencyStop() => LogIfError(Engine.EmergencyStop(MachineId));

    /// <summary>
    /// Logs an error returned by the engine, if there is one.
    /// </summary>
    /// <param name="result">The result returned by the engine.</param>
    private void LogIfError(Result result)
    {
        if (result.IsError)
            ResultMessageLogger.Log($"Error: {result.Exception.Message}");
    }

    /// <summary>
    /// Restarts a machine stopped by an error or an emergency stop.
    /// </summary>
    [RelayCommand]
    public void ClearFaults() => LogIfError(Engine.ClearFaults(MachineId));

    [RelayCommand]
    public void Example2()
    {

    }
}