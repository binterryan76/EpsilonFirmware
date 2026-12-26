using GenericHelpers;

namespace EpsilonCore.Scripting;

/// <summary>
/// Runs C# scripts for the engine (implemented by EpsilonScripting, so EpsilonCore doesn't carry a compiler). Set it
/// with <see cref="Engine.EpsilonEngine.ScriptRunner"/>; without one, a <see cref="Commands.ScriptCommands.RunScriptCommand"/>
/// fails with <see cref="Machines.Faults.FaultType.ScriptFailed"/>.
/// </summary>
public interface IScriptRunner
{
    /// <summary>
    /// The supported scripts (<see cref="SupportedScripts"/>), compiled. The engine registers them on every machine it
    /// adds, before anything else is queued; a machine overrides one by adding a script with the same name.
    /// </summary>
    public IReadOnlyList<ICompiledScript> SupportedScripts { get; }

    /// <summary>
    /// Runs a called script and returns once it has finished. Called on a thread of the script's own, never on the
    /// planner, I/O or UI thread, so it may block.
    /// </summary>
    /// <param name="call">The call: the script, its arguments and the frame it enqueues into.</param>
    /// <returns>Success, or why the script failed (it threw, returned an error or didn't compile). A cancelled
    /// script's result is ignored.</returns>
    public Result Run(ScriptCall call);
}
