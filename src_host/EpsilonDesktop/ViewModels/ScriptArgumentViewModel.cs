using CommunityToolkit.Mvvm.ComponentModel;
using EpsilonCore.Scripting;
using GenericHelpers;
using System.Globalization;
using UnitsNet;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// One parameter's row in <see cref="Views.RunScriptWindow"/>: its name, type and description, and the value typed for
/// it (a check box for a flag), filled in with its default.
/// </summary>
public partial class ScriptArgumentViewModel : ObservableObject
{
    /// <summary>
    /// The parameter as the script declares it.
    /// </summary>
    public ScriptParameter Parameter { get; }

    /// <summary>
    /// The parameter's name, marked "*" if a call must give it.
    /// </summary>
    public string NameText => Parameter.Required ? $"{Parameter.Name} *" : Parameter.Name;

    /// <summary>
    /// What the value must be, such as "a Length (with its unit, such as 5 mm)", "a number" or "text".
    /// </summary>
    public string TypeText => Parameter.ValueType == typeof(string) ? "text"
        : Parameter.ValueType == typeof(double) || Parameter.ValueType == typeof(bool) ? ScriptParameter.DescribeType(Parameter.ValueType)
        : $"{ScriptParameter.DescribeType(Parameter.ValueType)} (with its unit, such as {ExampleQuantity()})";

    /// <summary>
    /// What the parameter is, as the script describes it.
    /// </summary>
    public string Description => Parameter.Description;

    /// <summary>
    /// True for a flag, shown as a check box instead of a text box.
    /// </summary>
    public bool IsFlag => Parameter.ValueType == typeof(bool);

    /// <summary>
    /// The value typed for a parameter that isn't a flag. Empty leaves it out, so the script's default is used.
    /// </summary>
    [ObservableProperty]
    public partial string ValueText { get; set; }

    /// <summary>
    /// The value of a flag.
    /// </summary>
    [ObservableProperty]
    public partial bool FlagValue { get; set; }

    /// <summary>
    /// Creates a row for a parameter, filled in with its default.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    public ScriptArgumentViewModel(ScriptParameter parameter)
    {
        Parameter = parameter;
        ValueText = parameter.Default is { } value && !IsFlag ? FormatValue(value) : "";
        FlagValue = parameter.Default is true;
    }

    /// <summary>
    /// Formats a quantity of the parameter's type in its default unit, for <see cref="TypeText"/>.
    /// </summary>
    /// <returns>Such as "5 mm", or "5 and its unit" if the type isn't a UnitsNet quantity.</returns>
    private string ExampleQuantity() =>
        Quantity.Infos.FirstOrDefault(info => info.ValueType == Parameter.ValueType) is QuantityInfo info
            ? Quantity.From(5, info.BaseUnitInfo.Value).ToString(CultureInfo.CurrentCulture)
            : "5 and its unit";

    /// <summary>
    /// Formats a default so that parsing it gives it back.
    /// </summary>
    /// <param name="value">The default.</param>
    /// <returns>Its text, such as "5 mm" or "0.5".</returns>
    private static string FormatValue(object value) => Convert.ToString(value, CultureInfo.CurrentCulture) ?? "";

    /// <summary>
    /// Reads the value entered, as the parameter's type.
    /// </summary>
    /// <returns>The value; null if the box was left empty (so the default is used); or why the text isn't the
    /// parameter's type.</returns>
    public Result<object?> Read()
    {
        if (IsFlag)
            return FlagValue;

        string text = ValueText.Trim();
        if (text.Length == 0)
            return new Result<object?>((object?)null);

        Type type = Parameter.ValueType;
        if (type == typeof(string))
            return text;
        if (type == typeof(double))
            return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double number) ? number
                : new FormatException($"{Parameter.Name} needs a number but got '{text}'.");
        return Quantity.TryParse(type, text, out IQuantity? quantity) && quantity is not null
            ? new Result<object?>(quantity)
            : new FormatException($"{Parameter.Name} needs {ScriptParameter.DescribeType(type)} with its unit (such as '{ExampleQuantity()}') but got '{text}'.");
    }
}
