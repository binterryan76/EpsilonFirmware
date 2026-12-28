using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Helpers;
using EpsilonCore.Machines;
using EpsilonCore.Scripting;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Planning;

/// <summary>
/// Adds up the run time of planned commands, in order. Scheduled commands and solved moves use their
/// <see cref="QueuedCommand.ExpectedDuration"/>; <see cref="IConditionalCommand"/>s use
/// <see cref="IConditionalCommand.EstimateDuration"/> with a <see cref="ThermalEstimate"/> that follows the heaters
/// over the estimated time; a <see cref="RunScriptCommand"/> uses its script's <see cref="ScriptDefinition.Estimate"/>
/// (if <see cref="EstimateScripts"/>). Instant commands and user inputs count as 0 s.
/// Not thread safe.
/// </summary>
/// <param name="measuredTemperature">Returns a thermometer's measured temperature, or null if it has none.</param>
public sealed class RunTimeEstimator(Func<uint, Temperature?> measuredTemperature)
{
    /// <summary>
    /// How deep script estimates are nested on this thread (a G-code script's estimate previews its commands, which
    /// may call scripts), so a script that calls itself can't recurse forever.
    /// </summary>
    [ThreadStatic]
    private static int scriptDepth;

    /// <summary>
    /// Collects the warnings of estimators used inside a script's estimate on this thread (a G-code script's preview),
    /// so they reach the estimator that called it; null outside one.
    /// </summary>
    [ThreadStatic]
    private static List<string>? nestedWarnings;

    private readonly List<string> warnings = [];

    /// <summary>
    /// True (the default) to estimate a <see cref="RunScriptCommand"/> with its script's
    /// <see cref="ScriptDefinition.Estimate"/>; false to count it as zero, as the engine's planner does, since it plans
    /// and estimates the script's own commands when the script runs.
    /// </summary>
    public bool EstimateScripts { get; init; } = true;

    /// <summary>
    /// Why estimates may be off: script calls whose script has no estimate (counted as zero) or that are nested deeper
    /// than <see cref="Constants.MAX_SCRIPT_CALL_DEPTH"/>, and calls that don't bind, including those inside scripts'
    /// estimates. Each once, in the order found.
    /// </summary>
    public IReadOnlyList<string> Warnings => warnings;

    /// <summary>
    /// The modelled temperatures.
    /// </summary>
    public ThermalEstimate Thermal { get; } = new(measuredTemperature);

    /// <summary>
    /// Total estimated run time of every command passed to <see cref="Estimate"/>.
    /// </summary>
    public Duration Total { get; private set; } = Duration.Zero;

    /// <summary>
    /// Estimates a planned command's run time, adds it to <see cref="Total"/> and lets the modelled heaters run for
    /// that long. Call it in the order the commands run, after their moves are solved.
    /// </summary>
    /// <param name="queuedCommand">A planned command.</param>
    /// <returns>The command, with <see cref="QueuedCommand.EstimatedDuration"/> set if it is conditional.</returns>
    public QueuedCommand Estimate(QueuedCommand queuedCommand)
    {
        MachineStatePredicted? machine = queuedCommand.InitialMachine ?? queuedCommand.ResultantMachine;
        Duration duration = queuedCommand.Command switch
        {
            IConditionalCommand conditionalCommand => conditionalCommand.EstimateDuration(queuedCommand, Thermal),
            RunScriptCommand call when EstimateScripts && machine is not null => EstimateScript(call, machine),
            _ => queuedCommand.ExpectedDuration,
        };
        if (duration < Duration.Zero)
            duration = Duration.Zero;

        if (machine is not null)
            Thermal.Advance(machine, duration);
        Total += duration;

        return queuedCommand.Command is IConditionalCommand
            ? queuedCommand with { EstimatedDuration = duration }
            : queuedCommand;
    }

    /// <summary>
    /// Estimates a script call with its script's <see cref="ScriptDefinition.Estimate"/>, warning when there is none.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="machine">The machine at the call.</param>
    /// <returns>The estimate, or zero if the script has none, the call doesn't bind or it is nested too deep.</returns>
    private Duration EstimateScript(RunScriptCommand call, MachineStatePredicted machine)
    {
        string where = call.Source is null ? "" : $" ({call.Source})";
        Result<(ScriptDefinition Definition, ScriptArguments Arguments)> bound = call.Bind(machine);
        if (bound.IsError)
        {
            Warn($"Script call '{call.Description}'{where} counts as taking no time: {bound.Exception.Message}");
            return Duration.Zero;
        }
        (ScriptDefinition definition, ScriptArguments arguments) = bound.Value;
        if (definition.Estimate is null)
        {
            Warn($"Script '{definition.Name}'{where} has no estimate, so it counts as taking no time");
            return Duration.Zero;
        }
        if (scriptDepth >= Constants.MAX_SCRIPT_CALL_DEPTH)
        {
            Warn($"Script '{definition.Name}'{where} is called more than {Constants.MAX_SCRIPT_CALL_DEPTH} deep, so it counts as taking no time");
            return Duration.Zero;
        }

        List<string>? outer = nestedWarnings;
        List<string> inner = [];
        nestedWarnings = inner;
        scriptDepth++;
        try
        {
            return definition.Estimate(machine, arguments);
        }
        catch (Exception exception)
        {
            inner.Add($"The estimate of script '{definition.Name}'{where} failed, so it counts as taking no time: {exception.Message}");
            return Duration.Zero;
        }
        finally
        {
            scriptDepth--;
            nestedWarnings = outer;
            foreach (string warning in inner)
                Warn(warning);
        }
    }

    /// <summary>
    /// Records a warning once, and passes it to the estimator whose script estimate this one runs inside, if any.
    /// </summary>
    /// <param name="warning">The warning.</param>
    private void Warn(string warning)
    {
        if (!warnings.Contains(warning))
            warnings.Add(warning);
        nestedWarnings?.Add(warning);
    }
}
