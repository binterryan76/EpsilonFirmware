using GenericHelpers;
using System.Collections.Immutable;

namespace EpsilonCore.Scripting;

/// <summary>
/// The arguments a script is called with, checked against its declared parameters and with their defaults filled in
/// (see <see cref="Bind"/>). A script reads them with typed getters, so it never parses text:
/// <c>Args.Get&lt;Length&gt;("Clearance")</c>. Names are matched ignoring case.
/// </summary>
public sealed class ScriptArguments
{
    /// <summary>
    /// No arguments, for a script that isn't called (such as a startup script).
    /// </summary>
    public static ScriptArguments None { get; } = new(ImmutableDictionary<string, object>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Creates arguments from values already checked.
    /// </summary>
    /// <param name="values">The values by name.</param>
    private ScriptArguments(IImmutableDictionary<string, object> values) => Values = values;

    /// <summary>
    /// The values by parameter name. Parameters left out with no default aren't in it.
    /// </summary>
    public IImmutableDictionary<string, object> Values { get; }

    /// <summary>
    /// Checks a call's arguments against a script's parameters and fills in the defaults.
    /// </summary>
    /// <param name="definition">The script.</param>
    /// <param name="arguments">The call's arguments by name, or null for none.</param>
    /// <returns>The arguments, or an error for an unknown argument, a missing required one or one of the wrong type.</returns>
    public static Result<ScriptArguments> Bind(ScriptDefinition definition, IReadOnlyDictionary<string, object>? arguments)
    {
        ImmutableDictionary<string, object>.Builder values = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object> given = new(arguments ?? ImmutableDictionary<string, object>.Empty, StringComparer.OrdinalIgnoreCase);

        foreach (ScriptParameter parameter in definition.Parameters)
        {
            if (given.Remove(parameter.Name, out object? value))
            {
                Result<object> converted = parameter.Convert(value);
                if (converted.IsError)
                    return converted.Exception;
                values[parameter.Name] = converted.Value!;
            }
            else if (parameter.Required)
                return new ArgumentException($"Script '{definition.Name}' needs argument '{parameter.Name}' ({parameter.Description}).");
            else if (parameter.Default is not null)
                values[parameter.Name] = parameter.Convert(parameter.Default).Value!;
        }

        if (given.Count > 0)
            return new ArgumentException($"Script '{definition.Name}' has no parameter '{given.Keys.First()}'.");
        return new ScriptArguments(values.ToImmutable());
    }

    /// <summary>
    /// Checks whether an argument was given or has a default.
    /// </summary>
    /// <param name="name">The parameter's name.</param>
    /// <returns>True if it has a value.</returns>
    public bool Has(string name) => Values.ContainsKey(name);

    /// <summary>
    /// Reads an argument.
    /// </summary>
    /// <typeparam name="T">Its type: the parameter's declared type.</typeparam>
    /// <param name="name">The parameter's name.</param>
    /// <returns>The value, or an error if it has none or it isn't a <typeparamref name="T"/>.</returns>
    public Result<T> Get<T>(string name)
    {
        if (!Values.TryGetValue(name, out object? value))
            return new KeyNotFoundException($"Argument '{name}' wasn't given and has no default.");
        if (value is not T typed)
            return new InvalidCastException($"Argument '{name}' is {ScriptParameter.DescribeType(value.GetType())}, not {ScriptParameter.DescribeType(typeof(T))}.");
        return typed;
    }

    /// <summary>
    /// Reads an argument, or a fallback if it has no value.
    /// </summary>
    /// <typeparam name="T">Its type: the parameter's declared type.</typeparam>
    /// <param name="name">The parameter's name.</param>
    /// <param name="fallback">The value to use if it has none.</param>
    /// <returns>The value or <paramref name="fallback"/>.</returns>
    /// <exception cref="InvalidCastException">The argument isn't a <typeparamref name="T"/>.</exception>
    public T GetOr<T>(string name, T fallback) => Values.TryGetValue(name, out object? value) ? (T)value : fallback;

    /// <summary>
    /// Describes the arguments for messages.
    /// </summary>
    /// <returns>Such as "Axes=X, Clearance=5 mm".</returns>
    public override string ToString() => string.Join(", ", Values.Select(pair => $"{pair.Key}={pair.Value}"));
}
