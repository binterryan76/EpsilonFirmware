using EpsilonCore.Machines;
using GenericHelpers;
using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnitsNet;

namespace EpsilonGCodeInterpreter.Schema;

/// <summary>
/// Whether a word needs a value.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ValueMode>))]
internal enum ValueMode
{
    /// <summary>
    /// The word must have a value, so a word without one is never this parameter.
    /// </summary>
    VALUE_REQUIRED,

    /// <summary>
    /// The word must not have a value.
    /// </summary>
    VALUE_DISALLOWED,

    /// <summary>
    /// The word may have a value.
    /// </summary>
    VALUE_OPTIONAL,
}

/// <summary>
/// The kind of value a parameter takes.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ParameterValueType>))]
internal enum ParameterValueType
{
    /// <summary>
    /// A number, which is a quantity if the parameter has a unit type.
    /// </summary>
    Number,

    /// <summary>
    /// A quoted string.
    /// </summary>
    String,
}

/// <summary>
/// A unit for each unit set, as in the schema file.
/// </summary>
/// <param name="Metric">The unit under G21.</param>
/// <param name="Imperial">The unit under G20.</param>
internal sealed record UnitSetUnits(string Metric, string Imperial)
{
    /// <summary>
    /// The unit for a unit set.
    /// </summary>
    /// <param name="unitSet">The unit set.</param>
    /// <returns><see cref="Metric"/> or <see cref="Imperial"/>.</returns>
    public string For(UnitSet unitSet) => unitSet == UnitSet.Imperial ? Imperial : Metric;
}

/// <summary>
/// A kind of value and the units it accepts, as in the schema file.
/// </summary>
/// <param name="Name">The name parameters use for it.</param>
/// <param name="Quantity">The UnitsNet quantity's name, such as Length.</param>
/// <param name="Units">Each accepted unit as written (case-sensitive), mapped to its UnitsNet unit's name.</param>
internal sealed record UnitTypeDefinition(string Name, string Quantity, IReadOnlyDictionary<string, string> Units)
{
    /// <summary>
    /// Each accepted unit as written mapped to its UnitsNet unit, filled in by <see cref="GCodeSchema.Load(string)"/>.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, Enum> UnitsNetUnits { get; set; } = ImmutableDictionary<string, Enum>.Empty;

    /// <summary>
    /// Makes a quantity of this type.
    /// </summary>
    /// <param name="value">The number.</param>
    /// <param name="unit">The unit as written; it must be one of <see cref="Units"/>.</param>
    /// <returns>The quantity, or an error if the unit isn't accepted.</returns>
    public Result<IQuantity> Make(double value, string unit)
    {
        if (!UnitsNetUnits.TryGetValue(unit, out Enum? unitsNetUnit))
            return new FormatException($"'{unit}' isn't a unit of {Name} (units are case-sensitive; accepted: {string.Join(", ", Units.Keys)})");
        return new Result<IQuantity>(UnitsNet.Quantity.From(value, unitsNetUnit));
    }
}

/// <summary>
/// The unit of an axis position without one, as in the schema file.
/// </summary>
/// <param name="UnitType">The name of the unit type.</param>
/// <param name="Metric">The unit under G21.</param>
/// <param name="Imperial">The unit under G20.</param>
internal sealed record AxisDefault(string UnitType, string Metric, string Imperial)
{
    /// <summary>
    /// The unit for a unit set.
    /// </summary>
    /// <param name="unitSet">The unit set.</param>
    /// <returns><see cref="Metric"/> or <see cref="Imperial"/>.</returns>
    public string For(UnitSet unitSet) => unitSet == UnitSet.Imperial ? Imperial : Metric;
}

/// <summary>
/// The defaults of linear and rotational axis positions, as in the schema file.
/// </summary>
/// <param name="Linear">For linear axes.</param>
/// <param name="Rotational">For rotational axes.</param>
internal sealed record AxisDefaultUnits(AxisDefault Linear, AxisDefault Rotational);

/// <summary>
/// A parameter of a command, as in the schema file.
/// </summary>
/// <param name="Name">Its name.</param>
/// <param name="Aliases">Its other names, or null.</param>
/// <param name="Description">What it is.</param>
/// <param name="ValueType">The kind of value, <see cref="ParameterValueType.Number"/> by default.</param>
/// <param name="UnitType">The name of its unit type, or null for a plain number or a string.</param>
/// <param name="DefaultUnits">The unit of a plain number in each unit set, with <paramref name="UnitType"/>.</param>
/// <param name="ValueMode">Whether it needs a value, <see cref="Schema.ValueMode.VALUE_REQUIRED"/> by default.</param>
internal sealed record ParameterDefinition(
    string Name,
    IReadOnlyList<string>? Aliases,
    string Description,
    ParameterValueType ValueType = ParameterValueType.Number,
    string? UnitType = null,
    UnitSetUnits? DefaultUnits = null,
    ValueMode ValueMode = ValueMode.VALUE_REQUIRED)
{
    /// <summary>
    /// Its name and aliases.
    /// </summary>
    public IEnumerable<string> AllNames => [Name, .. Aliases ?? []];

    /// <summary>
    /// Its unit type, filled in by <see cref="GCodeSchema.Load(string)"/>.
    /// </summary>
    [JsonIgnore]
    public UnitTypeDefinition? Units { get; set; }
}

/// <summary>
/// A command, as in the schema file.
/// </summary>
/// <param name="Name">Its name, such as G1 or M862.1.</param>
/// <param name="Aliases">Its other names, or null.</param>
/// <param name="Description">What it does.</param>
/// <param name="Parameters">Its parameters, or null.</param>
/// <param name="TakesAxes">True if words that aren't parameters, units or commands are axis words.</param>
/// <param name="AxisValues">Whether axis words need a value.</param>
/// <param name="TakesArguments">True if words that aren't parameters are script arguments.</param>
/// <param name="RestOfLine">True if the rest of the line, up to a ';', is one string.</param>
/// <param name="IgnoresParameters">True if the rest of the line, up to a ';', belongs to it and is ignored.</param>
/// <param name="Unsupported">True if it is skipped with an unsupported command warning.</param>
/// <param name="NumberParameter">For a one-letter command, the parameter its classic form's number is (<c>T1</c> is
/// <c>T</c> with <c>TOOL</c> 1, and <c>T-1</c> keeps its sign), or null.</param>
internal sealed record CommandDefinition(
    string Name,
    IReadOnlyList<string>? Aliases,
    string Description,
    IReadOnlyList<ParameterDefinition>? Parameters,
    bool TakesAxes = false,
    ValueMode AxisValues = ValueMode.VALUE_REQUIRED,
    bool TakesArguments = false,
    bool RestOfLine = false,
    bool IgnoresParameters = false,
    bool Unsupported = false,
    string? NumberParameter = null)
{
    /// <summary>
    /// Its name and aliases.
    /// </summary>
    public IEnumerable<string> AllNames => [Name, .. Aliases ?? []];

    /// <summary>
    /// Its parameters, never null.
    /// </summary>
    public IReadOnlyList<ParameterDefinition> AllParameters => Parameters ?? [];

    /// <summary>
    /// Finds a parameter by one of its names, ignoring case.
    /// </summary>
    /// <param name="name">The name as written.</param>
    /// <returns>The parameter, or null.</returns>
    public ParameterDefinition? FindParameter(string name) => AllParameters.FirstOrDefault(parameter =>
        parameter.AllNames.Any(alias => alias.Equals(name, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// A unit that is also the name of a parameter of the same command that may be given without a value, as in the
/// schema file.
/// </summary>
/// <param name="Command">The command's name.</param>
/// <param name="Unit">The unit, as written.</param>
/// <param name="Parameter">The parameter's name.</param>
internal sealed record ClashDefinition(string Command, string Unit, string Parameter);

/// <summary>
/// The G-code the interpreter accepts, loaded from the embedded <c>gcode.schema.jsonc</c>: commands, their parameters,
/// the units of each kind of value and the clashes. Immutable once loaded.
/// </summary>
internal sealed class GCodeSchema
{
    /// <summary>
    /// The name of the embedded schema resource.
    /// </summary>
    public const string SCHEMA_RESOURCE = "EpsilonGCodeInterpreter.gcode.schema.jsonc";

    /// <summary>
    /// The name of the embedded JSON Schema resource that describes the schema's format.
    /// </summary>
    public const string FORMAT_RESOURCE = "EpsilonGCodeInterpreter.gcode-schema-format.schema.json";

    /// <summary>
    /// The options the schema is read with: comments and trailing commas allowed, names in camel case.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>
    /// The embedded schema, loaded on first use.
    /// </summary>
    private static readonly Lazy<GCodeSchema> Embedded = new(() =>
    {
        Result<GCodeSchema> schema = Load(ReadResource(SCHEMA_RESOURCE));
        return schema.IsSuccess ? schema.Value! : throw new InvalidOperationException($"The embedded G-code schema is invalid: {schema.Exception.Message}");
    });

    /// <summary>
    /// Commands by each of their names, upper case.
    /// </summary>
    private readonly Dictionary<string, CommandDefinition> commandsByName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates a schema from its parts; use <see cref="Load(string)"/>.
    /// </summary>
    /// <param name="unitTypes">The unit types.</param>
    /// <param name="axisDefaultUnits">The axes' default units.</param>
    /// <param name="commands">The commands.</param>
    /// <param name="clashes">The clashes.</param>
    private GCodeSchema(IReadOnlyList<UnitTypeDefinition> unitTypes, AxisDefaultUnits axisDefaultUnits,
        IReadOnlyList<CommandDefinition> commands, IReadOnlyList<ClashDefinition> clashes)
    {
        UnitTypes = unitTypes;
        AxisDefaultUnits = axisDefaultUnits;
        Commands = commands;
        Clashes = clashes;
    }

    /// <summary>
    /// The embedded schema.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if the embedded schema is invalid.</exception>
    public static GCodeSchema Default => Embedded.Value;

    /// <summary>
    /// The unit types.
    /// </summary>
    public IReadOnlyList<UnitTypeDefinition> UnitTypes { get; }

    /// <summary>
    /// The axes' default units.
    /// </summary>
    public AxisDefaultUnits AxisDefaultUnits { get; }

    /// <summary>
    /// The unit types of axis positions: linear, then rotational.
    /// </summary>
    public IReadOnlyList<UnitTypeDefinition> AxisUnitTypes => [UnitType(AxisDefaultUnits.Linear.UnitType)!, UnitType(AxisDefaultUnits.Rotational.UnitType)!];

    /// <summary>
    /// The commands.
    /// </summary>
    public IReadOnlyList<CommandDefinition> Commands { get; }

    /// <summary>
    /// The clashes.
    /// </summary>
    public IReadOnlyList<ClashDefinition> Clashes { get; }

    /// <summary>
    /// Reads an embedded resource of this assembly.
    /// </summary>
    /// <param name="name">The resource's name.</param>
    /// <returns>Its text.</returns>
    /// <exception cref="InvalidOperationException">Thrown if there is no such resource.</exception>
    public static string ReadResource(string name)
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Resource '{name}' is missing.");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Reads a schema and checks it: every unit maps to a UnitsNet unit of its quantity, every parameter's unit type
    /// and default units exist, names are unique per command and across commands, and every clash is real.
    /// </summary>
    /// <param name="json">The schema, JSON with comments and trailing commas.</param>
    /// <returns>The schema, or why it is invalid.</returns>
    public static Result<GCodeSchema> Load(string json)
    {
        SchemaFile? file;
        try
        {
            file = JsonSerializer.Deserialize<SchemaFile>(json, JsonOptions);
        }
        catch (JsonException exception)
        {
            return new FormatException($"The G-code schema isn't valid JSON for its format: {exception.Message}", exception);
        }
        if (file is null)
            return new FormatException("The G-code schema is empty.");

        foreach (UnitTypeDefinition unitType in file.UnitTypes)
        {
            if (!UnitsNet.Quantity.ByName.TryGetValue(unitType.Quantity, out QuantityInfo? info))
                return new FormatException($"Unit type '{unitType.Name}' has unknown quantity '{unitType.Quantity}'.");
            Dictionary<string, Enum> units = new(StringComparer.Ordinal);
            foreach ((string written, string unitName) in unitType.Units)
            {
                if (!Enum.TryParse(info.UnitType, unitName, out object? unit))
                    return new FormatException($"Unit '{written}' of '{unitType.Name}' maps to '{unitName}', which isn't a {info.UnitType.Name}.");
                units[written] = (Enum)unit;
            }
            unitType.UnitsNetUnits = units;
        }

        GCodeSchema schema = new(file.UnitTypes, file.AxisDefaultUnits, file.Commands, file.Clashes);
        foreach (AxisDefault axisDefault in (AxisDefault[])[file.AxisDefaultUnits.Linear, file.AxisDefaultUnits.Rotational])
        {
            UnitTypeDefinition? unitType = schema.UnitType(axisDefault.UnitType);
            if (unitType is null || !unitType.Units.ContainsKey(axisDefault.Metric) || !unitType.Units.ContainsKey(axisDefault.Imperial))
                return new FormatException($"The axes' default units {axisDefault} aren't units of a unit type.");
        }

        foreach (CommandDefinition command in file.Commands)
        {
            foreach (string name in command.AllNames)
                if (!schema.commandsByName.TryAdd(name, command))
                    return new FormatException($"Command name '{name}' is used twice.");
            HashSet<string> parameterNames = new(StringComparer.OrdinalIgnoreCase);
            foreach (ParameterDefinition parameter in command.AllParameters)
            {
                foreach (string name in parameter.AllNames)
                    if (!parameterNames.Add(name))
                        return new FormatException($"Parameter name '{name}' is used twice in {command.Name}.");
                if (parameter.UnitType is null)
                    continue;
                parameter.Units = schema.UnitType(parameter.UnitType);
                if (parameter.Units is null)
                    return new FormatException($"Parameter {parameter.Name} of {command.Name} has unknown unit type '{parameter.UnitType}'.");
                if (parameter.DefaultUnits is null || !parameter.Units.Units.ContainsKey(parameter.DefaultUnits.Metric) ||
                    !parameter.Units.Units.ContainsKey(parameter.DefaultUnits.Imperial))
                    return new FormatException($"Parameter {parameter.Name} of {command.Name} needs default units of {parameter.UnitType}.");
            }
            if (command.NumberParameter is string numberParameter && (command.Name.Length != 1 || !char.IsAsciiLetter(command.Name[0]) ||
                command.FindParameter(numberParameter) is not { ValueType: ParameterValueType.Number }))
                return new FormatException($"Command {command.Name} has number parameter '{numberParameter}': only a one-letter command can have one, and it must be a number parameter of the command.");
        }

        HashSet<ClashDefinition> real = [.. schema.FindClashes()];
        foreach (ClashDefinition clash in file.Clashes)
            if (!real.Contains(clash))
                return new FormatException($"Clash {clash} isn't a clash.");
        return schema;
    }

    /// <summary>
    /// Finds a command by one of its names, ignoring case.
    /// </summary>
    /// <param name="name">The name, with a classic command's number normalized (G1, not G01).</param>
    /// <returns>The command, or null.</returns>
    public CommandDefinition? FindCommand(string name) => commandsByName.GetValueOrDefault(name);

    /// <summary>
    /// Finds a unit type by name.
    /// </summary>
    /// <param name="name">Its name.</param>
    /// <returns>The unit type, or null.</returns>
    public UnitTypeDefinition? UnitType(string name) => UnitTypes.FirstOrDefault(unitType => unitType.Name == name);

    /// <summary>
    /// True if a text is a unit of any unit type.
    /// </summary>
    /// <param name="text">The text, case-sensitive.</param>
    /// <returns>True if it is a unit.</returns>
    public bool IsAnyUnit(string text) => UnitTypes.Any(unitType => unitType.Units.ContainsKey(text));

    /// <summary>
    /// Every clash in the schema: a unit of a parameter of a command (or, for a command that takes axes, of an axis
    /// position) that is also, ignoring case, a name of a parameter of that command that may be given without a value.
    /// </summary>
    /// <returns>The clashes.</returns>
    public IEnumerable<ClashDefinition> FindClashes()
    {
        foreach (CommandDefinition command in Commands)
        {
            IEnumerable<string> units = command.AllParameters.SelectMany(parameter => parameter.Units?.Units.Keys ?? []);
            if (command.TakesAxes)
                units = units.Concat(AxisUnitTypes.SelectMany(unitType => unitType.Units.Keys));
            if (command.TakesArguments)
                units = units.Concat(UnitTypes.SelectMany(unitType => unitType.Units.Keys));
            foreach (string unit in units.Distinct())
                foreach (ParameterDefinition parameter in command.AllParameters.Where(parameter => parameter.ValueMode != ValueMode.VALUE_REQUIRED))
                    foreach (string name in parameter.AllNames.Where(name => name.Equals(unit, StringComparison.OrdinalIgnoreCase)))
                        yield return new ClashDefinition(command.Name, unit, name);
        }
    }

    /// <summary>
    /// The schema file as JSON.
    /// </summary>
    /// <param name="UnitTypes">The unit types.</param>
    /// <param name="AxisDefaultUnits">The axes' default units.</param>
    /// <param name="Commands">The commands.</param>
    /// <param name="Clashes">The clashes.</param>
    private sealed record SchemaFile(
        IReadOnlyList<UnitTypeDefinition> UnitTypes,
        AxisDefaultUnits AxisDefaultUnits,
        IReadOnlyList<CommandDefinition> Commands,
        IReadOnlyList<ClashDefinition> Clashes)
    {
        /// <summary>
        /// The <c>$schema</c> reference, unused.
        /// </summary>
        [JsonPropertyName("$schema")]
        public string? SchemaReference { get; init; }
    }
}
