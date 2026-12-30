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
    /// The machine queue's status, such as Running, Paused or EmergencyStopped.
    /// </summary>
    [ObservableProperty]
    public partial MachineQueueStatus Status { get; set; }

    /// <summary>
    /// Estimated time until every queued command has run, such as "1:02:03", with "+" while it is still being estimated.
    /// </summary>
    [ObservableProperty]
    public partial string RemainingRunTime { get; set; } = "0:00:00";

    /// <summary>
    /// The speed factor to set, in percent, as typed by the user.
    /// </summary>
    [ObservableProperty]
    public partial string SpeedPercent { get; set; } = "100";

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
    /// <param name="jogDistancesLinear">Distances the linear jog buttons can move, or null for the defaults.</param>
    /// <param name="jogDistancesRotational">Distances the rotational jog buttons can move, or null for the defaults.</param>
    /// <returns>The view model, or an error if the machine queue doesn't exist.</returns>
    public static Result<MachineViewModel> New(
        EpsilonEngine engine,
        uint machineId,
        IResultMessageLogger resultMessageLogger,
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

        return new MachineViewModel(engine, machineId, machine, resultMessageLogger, jogAxisViewModel.Value,
            currentPositionViewModel, heatersViewModel, outputPinsViewModel, endstopsViewModel, inputsViewModel,
            toolsViewModel);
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
        ToolsViewModel toolsViewModel)
    {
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
        Status = engine.GetMachineQueueStatus(machineId) ?? MachineQueueStatus.Stopped;

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<StatusChangedEvent>("Show machine status", null,
                (e, _) => Helpers.RunOnUiThread(() => Status = e.Status))));

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.OnTimer("Show remaining run time", Duration.FromSeconds(1), null,
                (_, machine) =>
                {
                    string text = FormatRunTime(machine.RemainingRunTime, machine.IsRunTimeEstimateComplete);
                    Helpers.RunOnUiThread(() => RemainingRunTime = text);
                })));
    }

    /// <summary>
    /// Formats a run-time estimate as hours, minutes and seconds.
    /// </summary>
    /// <param name="remaining">The estimate.</param>
    /// <param name="isComplete">False to add "+" because the estimate is still growing.</param>
    /// <returns>The text, such as "1:02:03" or "0:00:42+".</returns>
    private static string FormatRunTime(Duration remaining, bool isComplete)
    {
        TimeSpan time = TimeSpan.FromSeconds(Math.Round(Math.Max(0, remaining.Seconds)));
        return $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}{(isComplete ? "" : "+")}";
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
    /// Pauses the machine.
    /// </summary>
    [RelayCommand]
    public void Pause() => LogIfError(Engine.Pause(MachineId));

    /// <summary>
    /// Resumes a paused machine.
    /// </summary>
    [RelayCommand]
    public void Resume() => LogIfError(Engine.Resume(MachineId));

    /// <summary>
    /// Restarts a machine stopped by an error or an emergency stop.
    /// </summary>
    [RelayCommand]
    public void ClearFaults() => LogIfError(Engine.ClearFaults(MachineId));

    /// <summary>
    /// Sets the machine's speed factor to <see cref="SpeedPercent"/>. Slowing down takes effect at once; speeding up
    /// takes effect after the moves about to run.
    /// </summary>
    [RelayCommand]
    public void SetSpeed()
    {
        if (!double.TryParse(SpeedPercent.Trim().TrimEnd('%'), out double percent))
        {
            ResultMessageLogger.Log($"Error: '{SpeedPercent}' isn't a speed percentage.");
            return;
        }

        LogIfError(Engine.SendImmediate(MachineId, new SetSpeedFactorImmediateCommand(percent / 100.0)));
    }

    [RelayCommand]
    public void Example2()
    {

    }
}