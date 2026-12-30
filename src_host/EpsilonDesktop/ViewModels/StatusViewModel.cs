using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using GenericHelpers;
using UnitsNet;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for <see cref="Views.StatusControl"/>: the machine queue's status and remaining run time, pause and
/// resume, the speed factor (the current one, and a box to set it) and the extrusion factor, which is only a
/// placeholder until the core has one.
/// </summary>
public partial class StatusViewModel : ObservableObject
{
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
    /// The current speed factor, such as "100%": the live one (<see cref="EpsilonCore.Motion.LiveAdjustments.SpeedFactor"/>),
    /// followed by the program's (<see cref="ProgramModes.SpeedFactor"/>) when that isn't 100%, since moves run at
    /// their product.
    /// </summary>
    [ObservableProperty]
    public partial string CurrentSpeedText { get; set; } = "100%";

    /// <summary>
    /// The speed factor to set, in percent, as typed by the user.
    /// </summary>
    [ObservableProperty]
    public partial string SpeedPercent { get; set; } = "100";

    /// <summary>
    /// The current extrusion factor. Always "100%": the core has no extrusion factor yet (G-code's <c>M221</c> is
    /// skipped as unsupported).
    /// </summary>
    public string CurrentExtrusionText => "100%";

    /// <summary>
    /// The extrusion factor to set, in percent. A placeholder: its box and button are disabled.
    /// </summary>
    [ObservableProperty]
    public partial string ExtrusionPercent { get; set; } = "100";

    /// <summary>
    /// Creates the view model and adds triggers that show the status when it changes and, every second, the remaining
    /// run time and the speed factor (which has no event of its own).
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public StatusViewModel(EpsilonEngine engine, uint machineId, IResultMessageLogger resultMessageLogger)
    {
        Engine = engine;
        MachineId = machineId;
        ResultMessageLogger = resultMessageLogger;
        Status = engine.GetMachineQueueStatus(machineId) ?? MachineQueueStatus.Stopped;
        if (engine.GetMachine(machineId) is { } machine)
            CurrentSpeedText = FormatSpeed(machine);

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<StatusChangedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show machine status", null,
                (e, _) => Helpers.RunOnUiThread(() => Status = e.Status))));

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.OnTimer($"{Constants.UI_TRIGGER_PREFIX}Show remaining run time and speed", Duration.FromSeconds(1), null,
                (_, machine) =>
                {
                    string runTime = FormatRunTime(machine.RemainingRunTime, machine.IsRunTimeEstimateComplete);
                    string speed = FormatSpeed(machine);
                    Helpers.RunOnUiThread(() =>
                    {
                        RemainingRunTime = runTime;
                        CurrentSpeedText = speed;
                    });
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
    /// Formats a machine's speed factor.
    /// </summary>
    /// <param name="machine">The machine.</param>
    /// <returns>The live speed factor in percent, such as "80%", followed by the program's if it isn't 100%, such as
    /// "80% (program 50%)".</returns>
    private static string FormatSpeed(Machine machine)
    {
        string live = $"{Math.Round(machine.LiveAdjustments.SpeedFactor * 100):0}%";
        double program = machine.CurrentState.ProgramModes.SpeedFactor;
        return program == 1 ? live : $"{live} (program {Math.Round(program * 100):0}%)";
    }

    /// <summary>
    /// Pauses the machine.
    /// </summary>
    [RelayCommand]
    public void Pause() => LogIfError(Engine.Pause(MachineId));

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
    /// Resumes a paused machine.
    /// </summary>
    [RelayCommand]
    public void Resume() => LogIfError(Engine.Resume(MachineId));

    /// <summary>
    /// Sets the machine's speed factor to <see cref="SpeedPercent"/> and shows it. Slowing down takes effect at once;
    /// speeding up takes effect after the moves about to run.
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
        if (Engine.GetMachine(MachineId) is { } machine)
            CurrentSpeedText = FormatSpeed(machine);
    }
}
