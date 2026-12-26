namespace EpsilonCore.Scripting;

/// <summary>
/// A script an <see cref="IScriptRunner"/> has compiled, so it can be registered with
/// <see cref="Commands.ScriptCommands.AddScriptCommand"/>: compiling takes seconds and never happens on the planner,
/// and compile errors show up when the script is added, not in the middle of a print. The compiled code stays with
/// the runner; the machine keeps only the <see cref="Definition"/>.
/// </summary>
public interface ICompiledScript
{
    /// <summary>
    /// The script's name, code and parameters.
    /// </summary>
    public ScriptDefinition Definition { get; }
}
