using EpsilonCore.Machines;

namespace EpsilonCore.Commands;

/// <summary>
/// Interface used by all commands.
/// Users creating custom commands need to use extreme caution and 
/// have good knowledge of the internal workings of the firmware.
/// </summary>
public interface ICommand
{
    /// <summary>
    /// Summary of what the command does.
    /// Exclude trailing periods from this string.
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// Where the command came from (a file, a script, the user interface or the terminal), its line there and the
    /// call stack that led to it, or null if unknown.
    /// </summary>
    public CommandSource? Source { get; }

    /// <summary>
    /// Indicates whether the command requires the machine to be at zero velocity before it can be run.
    /// </summary>
    public bool RequiresZeroVelocity { get; }

    /// <summary>
    /// This function should contain Enqueue logic specific to a particular command.
    /// This will perform any checks specific to a particular command and ensure 
    /// the command is ready to be applied to the <paramref name="initialMachine"/>.
    /// </summary>
    /// <param name="initialMachine"></param>
    /// <returns>A <see cref="QueuedCommand"/> containing the 
    /// <see cref="QueuedCommand.ResultantMachine"/> which will result when the command is applied and 
    /// <see cref="QueuedCommand.Messages"/> to send to the microcontrollers. The timing of each queued message is added
    /// by the engine right before it is sent.
    /// </returns>
    public QueuedCommand EnqueueCommandSpecific(MachineStatePredicted initialMachine);
}