using EpsilonCore.Commands;
using EpsilonCore.Extrusion;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Tools;
using EpsilonGCodeInterpreter.Parsing;
using EpsilonGCodeInterpreter.Schema;
using GenericHelpers;
using UnitsNet;

namespace EpsilonGCodeInterpreter.Binding;

/// <summary>
/// An axis word bound to an axis of the machine.
/// </summary>
/// <param name="IsLinear">True for a linear axis, false for a rotational one.</param>
/// <param name="AxisId">The axis's id in <see cref="Entities.AxesLinear"/> or <see cref="Entities.AxesRotational"/>.</param>
/// <param name="Name">The axis's name.</param>
/// <param name="Linear">The value of a linear axis word with a value, converted with its unit (or the unit set's).</param>
/// <param name="Rotational">The value of a rotational axis word with a value.</param>
/// <param name="HasValue">True if the word had a value.</param>
internal sealed record BoundAxis(bool IsLinear, uint AxisId, string Name, Length Linear, Angle Rotational, bool HasValue);

/// <summary>
/// What a binder works with: one parsed command, the machine state it runs on and its source, with helpers that read
/// parameters with the state's unit set and bind axis words to the machine's axes.
/// </summary>
/// <param name="Command">The parsed command.</param>
/// <param name="State">The machine when the command runs (the planner's latest planned state).</param>
/// <param name="Source">Where the command came from, for the commands it makes.</param>
/// <param name="Schema">The schema it was parsed with.</param>
internal sealed record BindContext(ParsedCommand Command, MachineStatePredicted State, CommandSource Source, GCodeSchema Schema)
{
    /// <summary>
    /// Names no axis may have to be used in G-code: they are command letters or line numbers, or (checked separately)
    /// a parameter of a move.
    /// </summary>
    private static readonly HashSet<string> ReservedAxisNames = new(["G", "M", "T", "N", "LINE"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The command's name, such as G1, for messages.
    /// </summary>
    public string Name => Command.Definition.Name;

    /// <summary>
    /// The unit set plain numbers are read in.
    /// </summary>
    public UnitSet UnitSet => State.ProgramModes.UnitSet;

    /// <summary>
    /// True if a parameter was given.
    /// </summary>
    /// <param name="name">One of its names.</param>
    /// <returns>True if it was given.</returns>
    public bool Has(string name) => Command.Parameter(name) is not null;

    /// <summary>
    /// Reads a parameter that is a quantity, converting a plain number with the unit set's default unit.
    /// </summary>
    /// <typeparam name="T">The quantity's type.</typeparam>
    /// <param name="name">One of the parameter's names; it must have a unit type of quantity <typeparamref name="T"/>.</param>
    /// <returns>The quantity, or an error if it wasn't given or its unit is wrong.</returns>
    public Result<T> Quantity<T>(string name) where T : IQuantity
    {
        ParameterDefinition parameter = Command.Definition.FindParameter(name)
            ?? throw new InvalidOperationException($"{Name} has no parameter {name} in the schema.");
        if (Command.Parameters.GetValueOrDefault(parameter) is not { Kind: WordValueKind.Number } word)
            return new ArgumentException($"{Name} needs {parameter.Name}");
        UnitTypeDefinition units = parameter.Units ?? throw new InvalidOperationException($"{parameter.Name} of {Name} has no unit type.");
        Result<IQuantity> quantity = units.Make(word.Number, word.Unit ?? parameter.DefaultUnits!.For(UnitSet));
        if (quantity.IsError)
            return new ArgumentException($"{parameter.Name} of {Name}: {quantity.Exception.Message}");
        return quantity.Value is T typed ? typed : throw new InvalidOperationException($"{parameter.Name} of {Name} isn't a {typeof(T).Name} in the schema.");
    }

    /// <summary>
    /// Reads a parameter that is a plain number.
    /// </summary>
    /// <param name="name">One of its names.</param>
    /// <param name="fallback">The value if it wasn't given or has no value.</param>
    /// <returns>The number.</returns>
    public double Number(string name, double fallback) =>
        Command.Parameter(name) is { Kind: WordValueKind.Number } word ? word.Number : fallback;

    /// <summary>
    /// Reads a parameter that is a string.
    /// </summary>
    /// <param name="name">One of its names.</param>
    /// <returns>The string, or an error if it wasn't given.</returns>
    public Result<string> Text(string name) =>
        Command.Parameter(name) is { Kind: WordValueKind.String, Text: string text } ? text : new ArgumentException($"{Name} needs {name}, a quoted string");

    /// <summary>
    /// Reads a tool number parameter, such as <c>T</c> of <c>M104</c>.
    /// </summary>
    /// <param name="name">One of its names.</param>
    /// <param name="tool">The tool, or null if it wasn't given.</param>
    /// <returns>Null, or an error if the value isn't a tool of the machine.</returns>
    public ArgumentException? GivenTool(string name, out Tool? tool)
    {
        tool = null;
        if (!Has(name))
            return null;
        double number = Number(name, double.NaN);
        if (number < 0 || number != Math.Floor(number) || number > uint.MaxValue)
            return Error($"{name} must be a tool number, not {Command.Parameter(name)}");
        return State.Entities.Tools.TryGetValue((uint)number, out tool)
            ? null
            : Error($"machine '{State.Name}' has no tool {(uint)number}");
    }

    /// <summary>
    /// Finds the one entity of a kind that belongs to a tool (<see cref="Tool.Owns"/>), the rule for defaults that
    /// follow the tool: a tool with exactly one uses it; a tool with none, or no tool, falls back to the machine's own
    /// default (so machines without tools work as before); a tool with several is an error naming the tool.
    /// </summary>
    /// <typeparam name="T">The kind of entity.</typeparam>
    /// <param name="tool">The tool, or null for none.</param>
    /// <param name="candidates">The machine's entities of the kind, by key.</param>
    /// <param name="what">What the entity is, for the error, such as <c>hotend temperature controllers</c>.</param>
    /// <param name="found">The tool's one entity, or null to fall back.</param>
    /// <returns>Null, or an error if the tool has several.</returns>
    public ArgumentException? OneOfTool<T>(Tool? tool, IEnumerable<(EntityKey Key, T Entity)> candidates, string what, out T? found) where T : class
    {
        found = null;
        if (tool is null)
            return null;
        List<T> owned = [.. candidates.Where(candidate => tool.Owns(State.Entities, candidate.Key)).Select(candidate => candidate.Entity)];
        if (owned.Count > 1)
            return Error($"tool {tool.Id} '{tool.Name}' has {owned.Count} {what}, so which one to use is ambiguous");
        found = owned.FirstOrDefault();
        return null;
    }

    /// <summary>
    /// Makes an error naming the command.
    /// </summary>
    /// <param name="message">What is wrong.</param>
    /// <returns>The error.</returns>
    public ArgumentException Error(string message) => new($"{Command.Text}: {message}");

    /// <summary>
    /// Binds the axis words to the machine's axes: a word is the axis with its name (ignoring case), or else, without
    /// a value, one axis per letter (<c>G28 XY</c>). An axis whose name is reserved (a command letter, a line number or
    /// a move's parameter) can't be used, nor one whose name is a unit written after a number. Values are converted
    /// with their unit, or the unit set's default for the kind of axis.
    /// </summary>
    /// <returns>The bound axes in order, or why a word doesn't bind.</returns>
    public Result<IReadOnlyList<BoundAxis>> Axes()
    {
        List<BoundAxis> bound = [];
        foreach (Word word in Command.AxisWords)
        {
            List<(bool IsLinear, uint Id, string Name)> axes = [];
            (bool IsLinear, uint Id, string Name)? toolExtrusion = null;
            if (word.Name.Equals("E", StringComparison.OrdinalIgnoreCase) && ActiveToolExtrusionAxis(out toolExtrusion) is ArgumentException ambiguous)
                return ambiguous;
            if (toolExtrusion is { } extrusion)
                axes.Add(extrusion);
            else if (FindAxis(word.Name) is { } whole)
                axes.Add(whole);
            else if (word.Kind == WordValueKind.None && word.Name.All(letter => FindAxis(letter.ToString()) is not null))
                axes.AddRange(word.Name.Select(letter => FindAxis(letter.ToString())!.Value));
            else
                return Error($"no parameter or axis '{word.Name}' (machine '{State.Name}' has axes {string.Join(", ", State.Entities.AxesLinear.Values.Select(axis => axis.Name).Concat(State.Entities.AxesRotational.Values.Select(axis => axis.Name)))})");

            foreach ((bool isLinear, uint id, string name) in axes)
            {
                Result check = CheckAxisName(name);
                if (check.IsError)
                    return check.Exception;
                if (word.UnitSeparate && word.Unit is string unit && FindAxis(unit) is not null)
                    return Error($"'{unit}' after {word.Name}{word.Text} is both a unit and an axis of machine '{State.Name}'; glue the unit to its number");
                if (bound.Any(axis => axis.IsLinear == isLinear && axis.AxisId == id))
                    return Error($"axis {name} is given twice");

                if (word.Kind != WordValueKind.Number)
                {
                    bound.Add(new BoundAxis(isLinear, id, name, Length.Zero, Angle.Zero, false));
                    continue;
                }
                AxisDefault axisDefault = isLinear ? Schema.AxisDefaultUnits.Linear : Schema.AxisDefaultUnits.Rotational;
                Result<IQuantity> value = Schema.UnitType(axisDefault.UnitType)!.Make(word.Number, word.Unit ?? axisDefault.For(UnitSet));
                if (value.IsError)
                    return Error($"{(isLinear ? "linear" : "rotational")} axis {name}: {value.Exception.Message}");
                bound.Add(isLinear
                    ? new BoundAxis(true, id, name, (Length)value.Value!, Angle.Zero, true)
                    : new BoundAxis(false, id, name, Length.Zero, (Angle)value.Value!, true));
            }
        }
        return bound;
    }

    /// <summary>
    /// The filament axis an <c>E</c> word moves when the active tool has exactly one extruder (<see cref="OneOfTool"/>):
    /// that extruder's, whatever it is named. Otherwise <c>E</c> is the axis named E, as without tools.
    /// </summary>
    /// <param name="axis">The axis, or null to look <c>E</c> up by name.</param>
    /// <returns>Null, or an error if the active tool has several extruders.</returns>
    private ArgumentException? ActiveToolExtrusionAxis(out (bool IsLinear, uint Id, string Name)? axis)
    {
        axis = null;
        ArgumentException? error = OneOfTool(State.ActiveTool,
            State.Entities.Extruders.Values.Select(extruder => ((EntityKey)new ExtruderKey(extruder.Id), extruder)), "extruders",
            out Extruder? found);
        if (error is not null)
            return error;
        if (found is not null && State.Entities.AxesLinear.TryGetValue(found.AxisId, out AxisLinear? filament))
            axis = (true, filament.Id, filament.Name);
        return null;
    }

    /// <summary>
    /// Finds an axis by name, ignoring case.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns>The axis, or null.</returns>
    private (bool IsLinear, uint Id, string Name)? FindAxis(string name)
    {
        if (State.Entities.AxesLinear.Values.FirstOrDefault(axis => axis.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is AxisLinear linear)
            return (true, linear.Id, linear.Name);
        if (State.Entities.AxesRotational.Values.FirstOrDefault(axis => axis.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is AxisRotational rotational)
            return (false, rotational.Id, rotational.Name);
        return null;
    }

    /// <summary>
    /// Refuses an axis whose name G-code can't reach: a command letter, a line number, or a name of a parameter of a
    /// move (it would always be read as that parameter).
    /// </summary>
    /// <param name="name">The axis's name.</param>
    /// <returns>Success, or why the axis can't be used.</returns>
    private Result CheckAxisName(string name)
    {
        bool moveParameter = Schema.Commands.Where(command => command.Name is "G0" or "G1")
            .SelectMany(command => command.AllParameters).SelectMany(parameter => parameter.AllNames)
            .Any(parameterName => parameterName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (ReservedAxisNames.Contains(name) || moveParameter)
            return Error($"axis '{name}' of machine '{State.Name}' can't be used in G-code: its name is {(moveParameter ? "a parameter of a move" : "a command letter or line number")}; rename it");
        return Result.Success;
    }
}
