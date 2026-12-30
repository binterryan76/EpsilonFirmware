using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Scripting;
using GenericHelpers;
using System.Collections.Immutable;
using System.Globalization;
using UnitsNet;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// One row of <see cref="Views.ScriptsControl"/>: a registered script or G-code macro, its parameters, a box for the
/// arguments of a call and a button that calls it with a <see cref="RunScriptCommand"/> from the user interface.
/// </summary>
public partial class ScriptRowViewModel : ObservableObject
{
    /// <summary>
    /// Separates the arguments typed in <see cref="ArgumentsText"/>, such as "Axes=X Y; Clearance=5 mm".
    /// </summary>
    private const char ARGUMENT_SEPARATOR = ';';

    /// <summary>
    /// The engine running the machine.
    /// </summary>
    private EpsilonEngine Engine { get; init; }
    /// <summary>
    /// Id of the machine queue.
    /// </summary>
    private uint MachineId { get; init; }
    /// <summary>
    /// Logger for messages to the user.
    /// </summary>
    private IResultMessageLogger ResultMessageLogger { get; init; }

    /// <summary>
    /// The script as registered, for its parameters.
    /// </summary>
    public ScriptDefinition Definition { get; private set; }

    /// <summary>
    /// The name it is called by, such as "Home".
    /// </summary>
    public string Name => Definition.Name;

    /// <summary>
    /// "Macro" for a G-code script, "Script" for a C# one.
    /// </summary>
    [ObservableProperty]
    public partial string KindText { get; private set; } = "";

    /// <summary>
    /// The parameters it declares, such as "Axes = """, or "None".
    /// </summary>
    [ObservableProperty]
    public partial string ParametersText { get; private set; } = "";

    /// <summary>
    /// Each parameter's type and description, and the file it came from, shown as a tooltip.
    /// </summary>
    [ObservableProperty]
    public partial string DetailsText { get; private set; } = "";

    /// <summary>
    /// True if it declares parameters, so the arguments box is enabled.
    /// </summary>
    [ObservableProperty]
    public partial bool HasParameters { get; private set; }

    /// <summary>
    /// The arguments for the next call, as typed: <c>Name=value</c> pairs separated by ";", each value in the
    /// parameter's type (a quantity with its unit such as "5 mm", a number, text or true/false).
    /// </summary>
    [ObservableProperty]
    public partial string ArgumentsText { get; set; } = "";

    /// <summary>
    /// Creates a row for a registered script.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="definition">The script as registered.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public ScriptRowViewModel(EpsilonEngine engine, uint machineId, ScriptDefinition definition, IResultMessageLogger resultMessageLogger)
    {
        Engine = engine;
        MachineId = machineId;
        ResultMessageLogger = resultMessageLogger;
        Definition = definition;
        Update(definition);
    }

    /// <summary>
    /// Shows a script registered again under the same name. Call on the UI thread.
    /// </summary>
    /// <param name="definition">The script as registered now.</param>
    public void Update(ScriptDefinition definition)
    {
        Definition = definition;
        KindText = definition.IsGCode ? "Macro" : "Script";
        HasParameters = definition.Parameters.Length > 0;
        ParametersText = HasParameters
            ? string.Join(", ", definition.Parameters.Select(parameter => parameter.Required ? $"{parameter.Name} (required)"
                : parameter.Default is null ? parameter.Name
                : $"{parameter.Name} = {FormatDefault(parameter.Default)}"))
            : "None";
        IEnumerable<string> details = definition.Parameters.Select(parameter =>
            $"{parameter.Name}: {ScriptParameter.DescribeType(parameter.ValueType)}. {parameter.Description}");
        if (definition.Path is string path)
            details = details.Append($"From {path}");
        DetailsText = string.Join(Environment.NewLine, details.DefaultIfEmpty(KindText));
    }

    /// <summary>
    /// Formats a parameter's default for <see cref="ParametersText"/>.
    /// </summary>
    /// <param name="value">The default.</param>
    /// <returns>Text in quotes (so an empty default shows), anything else as its own text, such as "5 mm".</returns>
    private static string FormatDefault(object value) =>
        value is string text ? $"\"{text}\"" : Convert.ToString(value, CultureInfo.CurrentCulture) ?? "";

    /// <summary>
    /// Calls the script with the typed arguments, at the end of the machine's queue. The arguments are parsed and
    /// checked against its parameters first (<see cref="ScriptArguments.Bind"/>), so a mistake is logged instead of
    /// stopping the machine's planning.
    /// </summary>
    [RelayCommand]
    private void Run()
    {
        Result<ImmutableDictionary<string, object>> arguments = ParseArguments();
        if (arguments.IsError)
        {
            ResultMessageLogger.Log($"Error: can't call {Name}: {arguments.Exception.Message}");
            return;
        }

        Result<ScriptArguments> bound = ScriptArguments.Bind(Definition, arguments.Value);
        if (bound.IsError)
        {
            ResultMessageLogger.Log($"Error: can't call {Name}: {bound.Exception.Message}");
            return;
        }

        Engine.EnqueueCommand(MachineId, new RunScriptCommand(Name, arguments.Value, CommandSource.UserInterface));
    }

    /// <summary>
    /// Parses <see cref="ArgumentsText"/> into arguments by parameter name, each value as its parameter's type.
    /// </summary>
    /// <returns>The arguments (empty if none were typed), or why one can't be parsed: it isn't <c>Name=value</c>, names
    /// no parameter, or its value isn't the parameter's type.</returns>
    private Result<ImmutableDictionary<string, object>> ParseArguments()
    {
        ImmutableDictionary<string, object>.Builder arguments = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in ArgumentsText.Split(ARGUMENT_SEPARATOR, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int equals = entry.IndexOf('=');
            if (equals <= 0)
                return new FormatException($"'{entry}' isn't Name=value.");

            string name = entry[..equals].Trim();
            string text = entry[(equals + 1)..].Trim();
            ScriptParameter? parameter = Definition.Parameters.FirstOrDefault(parameter =>
                parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (parameter is null)
                return new ArgumentException($"{Name} has no parameter '{name}'.");

            Result<object> value = ParseValue(parameter, text);
            if (value.IsError)
                return value.Exception;
            arguments[parameter.Name] = value.Value!;
        }
        return arguments.ToImmutable();
    }

    /// <summary>
    /// Parses one argument as its parameter's type.
    /// </summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="text">The typed value.</param>
    /// <returns>The value, or why it isn't the parameter's type.</returns>
    private static Result<object> ParseValue(ScriptParameter parameter, string text)
    {
        Type type = parameter.ValueType;
        if (type == typeof(string))
            return text;
        if (type == typeof(bool))
            return bool.TryParse(text, out bool flag) ? flag
                : new FormatException($"{parameter.Name} needs true or false but got '{text}'.");
        if (type == typeof(double))
            return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double number) ? number
                : new FormatException($"{parameter.Name} needs a number but got '{text}'.");
        return Quantity.TryParse(type, text, out IQuantity? quantity) && quantity is not null
            ? new Result<object>(quantity)
            : new FormatException($"{parameter.Name} needs {ScriptParameter.DescribeType(type)} with its unit (such as '5 mm') but got '{text}'.");
    }
}
