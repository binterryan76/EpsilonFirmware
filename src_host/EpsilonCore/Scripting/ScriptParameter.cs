using UnitsNet;

namespace EpsilonCore.Scripting;

/// <summary>
/// A parameter a registered script declares (see <see cref="ScriptDefinition"/>), so a call's arguments are checked
/// when the call is queued, not when the script runs.
/// </summary>
/// <param name="Name">The parameter's name, matched ignoring case (such as <c>Clearance</c>).</param>
/// <param name="ValueType">The type of its value: a UnitsNet quantity (such as <see cref="Length"/>),
/// <see cref="double"/> for a number, <see cref="string"/> or <see cref="bool"/> for a flag.</param>
/// <param name="Description">What it is, for users.</param>
/// <param name="Default">The value used when a call leaves it out, or null for none.</param>
/// <param name="Required">True if a call must give it. A parameter with a default needn't be required.</param>
public sealed record ScriptParameter(
    string Name,
    Type ValueType,
    string Description,
    object? Default = null,
    bool Required = false)
{
    /// <summary>
    /// Checks that the parameter's name, type and default are valid.
    /// </summary>
    /// <returns>An error message, or null if it is valid.</returns>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            return "A script parameter needs a name";
        if (!IsSupportedType(ValueType))
            return $"Parameter '{Name}' has type {ValueType.Name}; parameters are UnitsNet quantities, numbers (double), strings or flags (bool)";
        if (Default is not null && !ValueType.IsInstanceOfType(Normalize(Default)))
            return $"Parameter '{Name}' has a default of type {Default.GetType().Name}, not {ValueType.Name}";
        return null;
    }

    /// <summary>
    /// Converts an argument to the parameter's type, if it has it: whole numbers become <see cref="double"/>s.
    /// </summary>
    /// <param name="value">The argument.</param>
    /// <returns>The value as the parameter's type, or an error naming the parameter.</returns>
    public GenericHelpers.Result<object> Convert(object value)
    {
        object? normalized = Normalize(value);
        if (normalized is null || !ValueType.IsInstanceOfType(normalized))
            return new GenericHelpers.Result<object>(
                new ArgumentException($"Argument '{Name}' must be {DescribeType(ValueType)}, not {DescribeValue(value)}."));
        return new GenericHelpers.Result<object>(normalized);
    }

    /// <summary>
    /// Checks whether a type can be a parameter's.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>True for UnitsNet quantities, <see cref="double"/>, <see cref="string"/> and <see cref="bool"/>.</returns>
    public static bool IsSupportedType(Type type) =>
        type == typeof(double) || type == typeof(string) || type == typeof(bool) ||
        (type.IsValueType && typeof(IQuantity).IsAssignableFrom(type));

    /// <summary>
    /// Describes a parameter type for messages.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <returns>Such as "a Length", "a number" or "a flag".</returns>
    public static string DescribeType(Type type) =>
        type == typeof(double) ? "a number" :
        type == typeof(string) ? "a string" :
        type == typeof(bool) ? "a flag" :
        $"a {type.Name}";

    /// <summary>
    /// Describes a value for messages.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>Such as "a Speed (50 mm/s)".</returns>
    private static string DescribeValue(object value) => $"{DescribeType(value.GetType())} ({value})";

    /// <summary>
    /// Turns whole numbers and <see cref="float"/>s into <see cref="double"/>s and leaves everything else alone.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The value, or null for an unsupported number type.</returns>
    private static object? Normalize(object value) => value switch
    {
        int i => (double)i,
        uint u => (double)u,
        long l => (double)l,
        float f => (double)f,
        _ => value,
    };
}
