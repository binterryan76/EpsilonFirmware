using System.Collections.Immutable;

namespace EpsilonCore.Scripting;

/// <summary>
/// A script registered on a machine under a name (see <see cref="Commands.ScriptCommands.AddScriptCommand"/>): its
/// C# code and the parameters it declares. Only this is kept in <see cref="Machines.MachineStatePredicted.Scripts"/>;
/// the compiled code stays with the <see cref="IScriptRunner"/>.
/// </summary>
/// <param name="Name">The name it is called by, matched ignoring case (such as <c>Home</c>).</param>
/// <param name="Code">Its C# code.</param>
/// <param name="Parameters">The parameters it declares.</param>
/// <param name="Path">The file it came from, or null.</param>
public sealed record ScriptDefinition(
    string Name,
    string Code,
    ImmutableArray<ScriptParameter> Parameters,
    string? Path = null)
{
    /// <summary>
    /// Checks the name and parameters.
    /// </summary>
    /// <returns>An error message, or null if the definition is valid.</returns>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            return "A script needs a name";
        if (Parameters.IsDefault)
            return $"Script '{Name}' has no parameter list";
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (ScriptParameter parameter in Parameters)
        {
            if (parameter.Validate() is string error)
                return $"Script '{Name}': {error}";
            if (!names.Add(parameter.Name))
                return $"Script '{Name}' declares parameter '{parameter.Name}' twice";
        }
        return null;
    }
}
