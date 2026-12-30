using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.Scripting;
using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for <see cref="Views.RunScriptWindow"/>: a value for each of a script's parameters, read and checked
/// against them when Run is pressed.
/// </summary>
public partial class RunScriptViewModel : ObservableObject
{
    /// <summary>
    /// The script to call.
    /// </summary>
    public ScriptDefinition Definition { get; }

    /// <summary>
    /// The window's title, such as "Run ProbeMesh".
    /// </summary>
    public string Title => $"Run {Definition.Name}";

    /// <summary>
    /// One row per parameter, in the order the script declares them.
    /// </summary>
    public IReadOnlyList<ScriptArgumentViewModel> Arguments { get; }

    /// <summary>
    /// Why the values entered can't be used, or empty.
    /// </summary>
    [ObservableProperty]
    public partial string ErrorText { get; private set; } = "";

    /// <summary>
    /// The arguments read by the last successful <see cref="TryReadArguments"/>, by parameter name.
    /// </summary>
    public ImmutableDictionary<string, object> ReadArguments { get; private set; } = ImmutableDictionary<string, object>.Empty;

    /// <summary>
    /// Creates the view model for a script with parameters.
    /// </summary>
    /// <param name="definition">The script.</param>
    public RunScriptViewModel(ScriptDefinition definition)
    {
        Definition = definition;
        Arguments = [.. definition.Parameters.Select(parameter => new ScriptArgumentViewModel(parameter))];
    }

    /// <summary>
    /// Reads every value entered and checks them against the parameters (<see cref="ScriptArguments.Bind"/>): an empty
    /// box leaves its parameter out, so its default is used, and a required one must be given. On success the
    /// arguments are in <see cref="ReadArguments"/>; otherwise <see cref="ErrorText"/> says why.
    /// </summary>
    /// <returns>True if the values can be used.</returns>
    public bool TryReadArguments()
    {
        ImmutableDictionary<string, object>.Builder arguments =
            ImmutableDictionary.CreateBuilder<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (ScriptArgumentViewModel argument in Arguments)
        {
            Result<object?> value = argument.Read();
            if (value.IsError)
            {
                ErrorText = value.Exception.Message;
                return false;
            }
            if (value.Value is { } given)
                arguments[argument.Parameter.Name] = given;
        }

        Result<ScriptArguments> bound = ScriptArguments.Bind(Definition, arguments);
        if (bound.IsError)
        {
            ErrorText = bound.Exception.Message;
            return false;
        }

        ErrorText = "";
        ReadArguments = arguments.ToImmutable();
        return true;
    }
}
