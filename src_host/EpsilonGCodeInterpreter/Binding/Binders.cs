using EpsilonCore.Actuator;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ImmediateCommands;
using EpsilonCore.Commands.MotionCommands;
using EpsilonCore.Commands.ProgramCommands;
using EpsilonCore.Commands.QueueableCommands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.ThermalCommands;
using EpsilonCore.Commands.ToolCommands;
using EpsilonCore.IoDevices;
using EpsilonCore.Machines;
using EpsilonCore.Motion.Axis;
using EpsilonCore.Motion.Kinematics;
using EpsilonCore.Scripting;
using EpsilonCore.Thermal;
using EpsilonCore.Tools;
using EpsilonGCodeInterpreter.Parsing;
using EpsilonGCodeInterpreter.Schema;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonGCodeInterpreter.Binding;

/// <summary>
/// Turns each parsed command into EpsilonCore commands against the machine state it runs on: the binder of each
/// command in the schema, by its name. Commands marked unsupported share <see cref="Unsupported"/>. A binder reads
/// plain numbers in the state's unit set and positions in its positioning modes, so a program's modes apply where the
/// command runs; relative moves become absolute targets, so a command bound again after a pause still goes to the
/// same place.
/// </summary>
internal static class Binders
{
    /// <summary>
    /// The speed of a <c>G0</c> move: far above any actuator's limit, so the actuators' limits decide.
    /// </summary>
    private static readonly Speed RapidSpeed = Speed.FromMetersPerSecond(1000);

    /// <summary>
    /// The rotational speed of a <c>G0</c> move.
    /// </summary>
    private static readonly RotationalSpeed RapidRotationalSpeed = RotationalSpeed.FromRevolutionsPerSecond(1000);

    /// <summary>
    /// The binder of each supported command, by name.
    /// </summary>
    public static IReadOnlyDictionary<string, Func<BindContext, Result<IReadOnlyList<ICommand>>>> ByCommand { get; } =
        new Dictionary<string, Func<BindContext, Result<IReadOnlyList<ICommand>>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["G0"] = context => Move(context, rapid: true),
            ["G1"] = context => Move(context, rapid: false),
            ["G4"] = Dwell,
            ["G20"] = context => One(new SetUnitSetCommand(UnitSet.Imperial, context.Source)),
            ["G21"] = context => One(new SetUnitSetCommand(UnitSet.Metric, context.Source)),
            ["G28"] = Home,
            ["G90"] = context => One(new SetPositioningCommand(true, context.Source)),
            ["G91"] = context => One(new SetPositioningCommand(false, context.Source)),
            ["G10"] = SetToolOffsetG10,
            ["G92"] = SetPositions,
            ["M2"] = context => One(new WaitForMovesCommand(context.Source)),
            ["M17"] = context => Motors(context, true),
            ["M18"] = context => Motors(context, false),
            ["M84"] = context => Motors(context, false),
            ["M82"] = context => One(new SetExtrusionPositioningCommand(true, context.Source)),
            ["M83"] = context => One(new SetExtrusionPositioningCommand(false, context.Source)),
            ["M24"] = context => Skip(context, "a program only runs while the machine runs, so there is nothing to resume"),
            ["M25"] = context => One(new PauseQueueableCommand(context.Source)),
            ["M226"] = context => One(new PauseQueueableCommand(context.Source)),
            ["M600"] = context => One(new PauseQueueableCommand(context.Source)),
            ["M601"] = context => One(new PauseQueueableCommand(context.Source)),
            ["M98"] = CallScript,
            ["M104"] = context => Heat(context, HeaterKind.Hotend, wait: false),
            ["M109"] = context => Heat(context, HeaterKind.Hotend, wait: true),
            ["M116"] = WaitForHeaters,
            ["M140"] = context => Heat(context, HeaterKind.Bed, wait: false),
            ["M190"] = context => Heat(context, HeaterKind.Bed, wait: true),
            ["M141"] = context => Heat(context, HeaterKind.Chamber, wait: false),
            ["M191"] = context => Heat(context, HeaterKind.Chamber, wait: true),
            ["M106"] = context => Fan(context, on: true),
            ["M107"] = context => Fan(context, on: false),
            ["M108"] = context => Skip(context, "a program's commands wait for heaters only when they get there, so there is no heating to cancel"),
            ["M112"] = context => One(new EmergencyStopQueueableCommand(context.Source)),
            ["M105"] = context => One(new StatusQueryQueueableCommand(context.Source)),
            ["M114"] = context => One(new StatusQueryQueueableCommand(context.Source)),
            ["M119"] = context => One(new StatusQueryQueueableCommand(context.Source)),
            ["M204"] = SetAcceleration,
            ["M220"] = SetSpeedFactor,
            ["M290"] = Babystep,
            ["M218"] = SetToolOffsetM218,
            ["M400"] = context => One(new WaitForMovesCommand(context.Source)),
            ["T"] = ChangeTool,
            ["M6"] = context => Skip(context, "T changes the tool at once, so there is no tool change to complete"),
            ["M563"] = context => Skip(context, "tools are defined in setup scripts (AddToolCommand), not in G-code"),
            ["M999"] = context => Skip(context, "a program only runs with no faults latched, so there are none to clear"),
        };

    /// <summary>
    /// Finds the binder of a command.
    /// </summary>
    /// <param name="definition">The command in the schema.</param>
    /// <returns>Its binder, <see cref="Unsupported"/> for an unsupported command, or null if it has none.</returns>
    public static Func<BindContext, Result<IReadOnlyList<ICommand>>>? For(CommandDefinition definition) =>
        definition.Unsupported ? Unsupported : ByCommand.GetValueOrDefault(definition.Name);

    /// <summary>
    /// The binder of every unsupported command: a <see cref="SkippedCommand"/> with an unsupported command warning.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The skipped command.</returns>
    public static Result<IReadOnlyList<ICommand>> Unsupported(BindContext context) =>
        One(new SkippedCommand(context.Command.Text, SkipReason.Unsupported, context.Command.Definition.Description, context.Source));

    /// <summary>
    /// One command.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>A list of it.</returns>
    private static Result<IReadOnlyList<ICommand>> One(ICommand command) => new([command]);

    /// <summary>
    /// A command that can never do anything in a program: skipped with an unnecessary command warning.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <param name="why">Why it can do nothing.</param>
    /// <returns>The skipped command.</returns>
    private static Result<IReadOnlyList<ICommand>> Skip(BindContext context, string why) =>
        One(new SkippedCommand(context.Command.Text, SkipReason.Unnecessary, why, context.Source));

    /// <summary>
    /// <c>G0</c> and <c>G1</c>: a <see cref="SetFeedrateCommand"/> if it has F (or SPEED), then a move to the axis
    /// words' positions (absolute or relative by the positioning modes; filament axes by the extrusion mode). G1 moves
    /// at the feed rate: the toolhead's linear speed, or for a move of rotational axes only, degrees per minute with
    /// the feed rate's number (in mm/min, or in/min under G20). G0 moves as fast as the actuators allow. The move takes
    /// the print acceleration of <c>M204</c> if it moves a filament axis, otherwise its travel acceleration. A move to
    /// where the axes already are is left out.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <param name="rapid">True for G0.</param>
    /// <returns>The commands, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> Move(BindContext context, bool rapid)
    {
        ProgramModes modes = context.State.ProgramModes;
        List<ICommand> commands = [];
        Speed? feedRate = modes.FeedRate;
        if (context.Has("F") && context.Has("SPEED"))
            return context.Error("give F or SPEED, not both");
        if (context.Has("F") || context.Has("SPEED"))
        {
            Result<Speed> given = context.Quantity<Speed>(context.Has("F") ? "F" : "SPEED");
            if (given.IsError)
                return given.Exception;
            feedRate = given.Value;
            commands.Add(new SetFeedrateCommand(given.Value, context.Source));
        }

        Result<IReadOnlyList<BoundAxis>> axes = context.Axes();
        if (axes.IsError)
            return axes.Exception;
        if (axes.Value!.Count <= 0)
            return commands.Count > 0 ? commands : Skip(context, "it has no axes to move");

        Entities entities = context.State.Entities;
        Dictionary<uint, Length> linear = [];
        Dictionary<uint, Angle> rotational = [];
        bool extrudes = false, movesLinear = false, movesRotational = false;
        foreach (BoundAxis axis in axes.Value)
        {
            if (axis.IsLinear)
            {
                AxisLinear current = entities.AxesLinear[axis.AxisId];
                bool extrusion = entities.IsExtrusionAxis(axis.AxisId);
                Length target = axis.Linear;
                if (!(extrusion ? modes.AbsoluteExtrusion : modes.AbsoluteAxes))
                {
                    if (current.Pos is not Length position)
                        return context.Error($"axis {current.Name} must be homed before a relative move");
                    target = position + axis.Linear;
                }
                linear[axis.AxisId] = target;
                if (current.Pos is not Length start || Math.Abs((target - start).Meters) > 1e-12)
                {
                    extrudes |= extrusion;
                    movesLinear |= !extrusion;
                }
            }
            else
            {
                AxisRotational current = entities.AxesRotational[axis.AxisId];
                Angle target = axis.Rotational;
                if (!modes.AbsoluteAxes)
                {
                    if (current.Pos is not Angle position)
                        return context.Error($"axis {current.Name} must be homed before a relative move");
                    target = position + axis.Rotational;
                }
                rotational[axis.AxisId] = target;
                if (current.Pos is not Angle start || Math.Abs((target - start).Radians) > 1e-12)
                    movesRotational = true;
            }
        }
        if (!extrudes && !movesLinear && !movesRotational)
            return commands.Count > 0 ? commands : Skip(context, "the axes are already there");

        Speed? speedLinear = null;
        RotationalSpeed? speedRotational = null;
        if (rapid)
        {
            speedLinear = RapidSpeed;
            speedRotational = RapidRotationalSpeed;
        }
        else if (feedRate is not Speed feed)
            return context.Error("there is no feed rate: give F on this move or an earlier one");
        else if (movesLinear || extrudes || !movesRotational)
            speedLinear = feed;
        else
            speedRotational = RotationalSpeed.FromDegreesPerMinute(feed.As(context.UnitSet == UnitSet.Imperial ? UnitsNet.Units.SpeedUnit.InchPerMinute : UnitsNet.Units.SpeedUnit.MillimeterPerMinute));

        Result<MoveCommand> move = MoveCommand.New(linear.ToImmutableDictionary(), speedLinear, rotational.ToImmutableDictionary(),
            speedRotational, absoluteMove: true, context.Source, extrudes ? modes.PrintAcceleration : modes.TravelAcceleration);
        if (move.IsError)
            return context.Error(move.Exception.Message);
        commands.Add(move.Value!);
        return commands;
    }

    /// <summary>
    /// <c>G4</c>: a <see cref="DwellCommand"/> of P milliseconds or S seconds.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The dwell, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> Dwell(BindContext context)
    {
        if (context.Has("P") && context.Has("S"))
            return context.Error("give P or S, not both");
        if (!context.Has("P") && !context.Has("S"))
            return One(new DwellCommand(Duration.Zero, context.Source));
        Result<Duration> duration = context.Quantity<Duration>(context.Has("P") ? "P" : "S");
        return duration.IsError ? duration.Exception : One(new DwellCommand(duration.Value, context.Source));
    }

    /// <summary>
    /// <c>G28</c>: removes the program offsets of the axes to home (without axes, every axis but filament axes), then
    /// calls the supported script <c>Home</c> with their names. The axis words' values are ignored.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The commands, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> Home(BindContext context)
    {
        Result<IReadOnlyList<BoundAxis>> axes = context.Axes();
        if (axes.IsError)
            return axes.Exception;
        Entities entities = context.State.Entities;
        if (axes.Value!.Count <= 0)
        {
            return new([
                new ResetProgramOffsetsCommand(
                    [.. entities.AxesLinear.Keys.Where(id => !entities.IsExtrusionAxis(id))], [.. entities.AxesRotational.Keys], context.Source),
                new RunScriptCommand(SupportedScripts.HOME, null, context.Source),
            ]);
        }
        return new([
            new ResetProgramOffsetsCommand(
                [.. axes.Value.Where(axis => axis.IsLinear).Select(axis => axis.AxisId)],
                [.. axes.Value.Where(axis => !axis.IsLinear).Select(axis => axis.AxisId)], context.Source),
            new RunScriptCommand(SupportedScripts.HOME,
                ImmutableDictionary<string, object>.Empty.Add("Axes", string.Join(" ", axes.Value.Select(axis => axis.Name))), context.Source),
        ]);
    }

    /// <summary>
    /// <c>G92</c>: a <see cref="SetAxisPositionsCommand"/> to the axis words' positions (always absolute).
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The command, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> SetPositions(BindContext context)
    {
        Result<IReadOnlyList<BoundAxis>> axes = context.Axes();
        if (axes.IsError)
            return axes.Exception;
        return One(new SetAxisPositionsCommand(
            axes.Value!.Where(axis => axis.IsLinear).ToImmutableDictionary(axis => axis.AxisId, axis => axis.Linear),
            axes.Value!.Where(axis => !axis.IsLinear).ToImmutableDictionary(axis => axis.AxisId, axis => axis.Rotational),
            context.Source));
    }

    /// <summary>
    /// <c>M17</c>, <c>M18</c> and <c>M84</c>: a <see cref="SetMotorsEnabledCommand"/> for the given axes, or all.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <param name="enabled">True to enable.</param>
    /// <returns>The command, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> Motors(BindContext context, bool enabled)
    {
        Result<IReadOnlyList<BoundAxis>> axes = context.Axes();
        if (axes.IsError)
            return axes.Exception;
        if (axes.Value!.Count <= 0)
            return One(new SetMotorsEnabledCommand(enabled, Source: context.Source));
        return One(new SetMotorsEnabledCommand(enabled,
            [.. axes.Value.Where(axis => axis.IsLinear).Select(axis => axis.AxisId)],
            [.. axes.Value.Where(axis => !axis.IsLinear).Select(axis => axis.AxisId)], context.Source));
    }

    /// <summary>
    /// <c>M98</c> with a script's name: a <see cref="RunScriptCommand"/> with the other words as its arguments, each
    /// converted to its parameter's type (a flag without a value is true; a plain number for a length or angle takes the
    /// unit set's default; other quantities need a unit). A macro (a path ending in .gcode, .g or .txt) never gets here:
    /// it is expanded when translated.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The call, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> CallScript(BindContext context)
    {
        Result<string> name = context.Text("P");
        if (name.IsError)
            return name.Exception;
        if (!context.State.Scripts.TryGetValue(name.Value!, out ScriptDefinition? definition))
            return context.Error($"machine '{context.State.Name}' has no script '{name.Value}' (a macro's path must end in .gcode, .g or .txt)");

        ImmutableDictionary<string, object>.Builder arguments = ImmutableDictionary.CreateBuilder<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (Word word in context.Command.Arguments)
        {
            ScriptParameter? parameter = definition.Parameters.FirstOrDefault(parameter => parameter.Name.Equals(word.Name, StringComparison.OrdinalIgnoreCase));
            if (parameter is null)
                return context.Error($"script '{definition.Name}' has no parameter '{word.Name}' (it has {(definition.Parameters.Length > 0 ? string.Join(", ", definition.Parameters.Select(p => p.Name)) : "none")})");
            Result<object> value = ConvertArgument(context, parameter, word);
            if (value.IsError)
                return value.Exception;
            arguments[parameter.Name] = value.Value!;
        }
        return One(new RunScriptCommand(definition.Name, arguments.ToImmutable(), context.Source));
    }

    /// <summary>
    /// Converts a script argument to its parameter's type.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <param name="parameter">The parameter.</param>
    /// <param name="word">The word given for it.</param>
    /// <returns>The value, or why it doesn't fit.</returns>
    private static Result<object> ConvertArgument(BindContext context, ScriptParameter parameter, Word word)
    {
        Type type = parameter.ValueType;
        if (type == typeof(bool))
            return word.Kind switch
            {
                WordValueKind.None => true,
                WordValueKind.Number => word.Number != 0,
                _ => context.Error($"argument {parameter.Name} is a flag: give it without a value, or 0 or 1"),
            };
        if (type == typeof(string))
            return word.Kind switch
            {
                WordValueKind.String => word.Text!,
                WordValueKind.Number when word.Unit is null => word.Text!,
                _ => context.Error($"argument {parameter.Name} needs a quoted string"),
            };
        if (word.Kind != WordValueKind.Number)
            return context.Error($"argument {parameter.Name} needs {ScriptParameter.DescribeType(type)}");
        if (type == typeof(double))
            return word.Unit is null ? word.Number : context.Error($"argument {parameter.Name} is a plain number and takes no unit");

        UnitTypeDefinition? units = context.Schema.UnitTypes.FirstOrDefault(unitType => unitType.Quantity == type.Name);
        if (units is null)
            return context.Error($"argument {parameter.Name} is a {type.Name}, which G-code has no units for");
        string? unit = word.Unit;
        if (unit is null && type == typeof(Length))
            unit = context.Schema.AxisDefaultUnits.Linear.For(context.UnitSet);
        else if (unit is null && type == typeof(Angle))
            unit = context.Schema.AxisDefaultUnits.Rotational.For(context.UnitSet);
        if (unit is null)
            return context.Error($"argument {parameter.Name} needs a unit ({string.Join(", ", units.Units.Keys)})");
        Result<IQuantity> quantity = units.Make(word.Number, unit);
        return quantity.IsError ? context.Error($"argument {parameter.Name}: {quantity.Exception.Message}") : new Result<object>(quantity.Value!);
    }

    /// <summary>
    /// <c>M104</c>, <c>M109</c>, <c>M140</c>, <c>M190</c>, <c>M141</c> and <c>M191</c>: sets the target of the one
    /// temperature controller whose heater is of a kind, then (for the waiting ones) waits for it. A target of 0 °C or
    /// less turns the heater off without waiting. A machine with no heater of that kind, or several, is an error. For a
    /// hotend the controller follows the tool (<c>T</c>, or the active tool; <see cref="BindContext.OneOfTool"/>): the
    /// tool's one hotend controller, whether or not the tool is active; a tool with none falls back to the machine's.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <param name="kind">The kind of heater.</param>
    /// <param name="wait">True to wait for the temperature.</param>
    /// <returns>The commands, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> Heat(BindContext context, HeaterKind kind, bool wait)
    {
        Result<Temperature> target = context.Quantity<Temperature>("S");
        if (target.IsError)
            return target.Exception;
        Result<TempController> controller = kind == HeaterKind.Hotend ? HotendController(context) : ControllerOfKind(context, kind);
        if (controller.IsError)
            return controller.Exception;

        uint id = controller.Value!.Id;
        if (target.Value.DegreesCelsius <= 0)
            return One(new TurnHeaterOffCommand(id, context.Source));
        if (!wait)
            return One(new SetTargetTempCommand(id, target.Value, context.Source));
        return new([
            new SetTargetTempCommand(id, target.Value, context.Source),
            WaitForTempCommand.AroundTarget(id, target.Value, Tolerance(kind), Timeout(kind), context.Source),
        ]);
    }

    /// <summary>
    /// Finds the hotend temperature controller of <c>M104</c> and <c>M109</c>: the one of the tool <c>T</c> names, or
    /// of the active tool, if it has exactly one, otherwise the machine's one (<see cref="ControllerOfKind"/>).
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The controller, or why there is none.</returns>
    private static Result<TempController> HotendController(BindContext context)
    {
        if (context.GivenTool("T", out Tool? given) is ArgumentException invalid)
            return invalid;
        Entities entities = context.State.Entities;
        if (context.OneOfTool(given ?? context.State.ActiveTool,
                ControllersOfKind(entities, HeaterKind.Hotend).Select(controller => ((EntityKey)new TempControllerKey(controller.Id), controller)),
                "hotend temperature controllers", out TempController? found) is ArgumentException ambiguous)
            return ambiguous;
        return found ?? ControllerOfKind(context, HeaterKind.Hotend);
    }

    /// <summary>
    /// The temperature controllers whose heater is of a kind.
    /// </summary>
    /// <param name="entities">The machine's entities.</param>
    /// <param name="kind">The kind of heater.</param>
    /// <returns>The controllers.</returns>
    private static IEnumerable<TempController> ControllersOfKind(Entities entities, HeaterKind kind) =>
        entities.TempControllers.Values.Where(controller =>
            entities.Heaters.TryGetValue(controller.HeaterId, out Heater? heater) && heater.Kind == kind);

    /// <summary>
    /// Finds the one temperature controller whose heater is of a kind.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <param name="kind">The kind of heater.</param>
    /// <returns>The controller, or an error if there is none or several.</returns>
    private static Result<TempController> ControllerOfKind(BindContext context, HeaterKind kind)
    {
        List<TempController> controllers = [.. ControllersOfKind(context.State.Entities, kind)];
        return controllers.Count switch
        {
            0 => context.Error($"machine '{context.State.Name}' has no temperature controller for a {kind.ToString().ToLowerInvariant()} heater"),
            1 => controllers[0],
            _ => context.Error($"machine '{context.State.Name}' has {controllers.Count} {kind.ToString().ToLowerInvariant()} heaters; choosing one isn't supported yet"),
        };
    }

    /// <summary>
    /// <c>M116</c>: waits for every temperature controller whose heater is on to reach its target.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The waits, or a skipped command if no heater is on.</returns>
    private static Result<IReadOnlyList<ICommand>> WaitForHeaters(BindContext context)
    {
        Entities entities = context.State.Entities;
        List<ICommand> waits = [];
        foreach (TempController controller in entities.TempControllers.Values.OrderBy(controller => controller.Id))
        {
            if (!entities.Heaters.TryGetValue(controller.HeaterId, out Heater? heater) || !heater.Activated)
                continue;
            waits.Add(WaitForTempCommand.AroundTarget(controller.Id, controller.TargetTemp, Tolerance(heater.Kind), Timeout(heater.Kind), context.Source));
        }
        return waits.Count > 0 ? waits : Skip(context, "no heater is on");
    }

    /// <summary>
    /// How close to its target a heater of a kind must get to count as there.
    /// </summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The tolerance either way.</returns>
    private static TemperatureDelta Tolerance(HeaterKind kind) => kind switch
    {
        HeaterKind.Bed => TemperatureDelta.FromKelvins(2),
        HeaterKind.Chamber => TemperatureDelta.FromKelvins(5),
        _ => TemperatureDelta.FromKelvins(3),
    };

    /// <summary>
    /// How long a heater of a kind may take to get there before the wait fails.
    /// </summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The timeout.</returns>
    private static Duration Timeout(HeaterKind kind) => kind switch
    {
        HeaterKind.Hotend => Duration.FromMinutes(10),
        HeaterKind.Bed => Duration.FromMinutes(30),
        _ => Duration.FromMinutes(60),
    };

    /// <summary>
    /// <c>M106</c> and <c>M107</c>: sets the output device of type <see cref="IoDeviceType.Fan"/> with id P (0 by
    /// default) with a <see cref="SetPinOutputQueueableCommand"/>. S above 1 is 0 to 255, otherwise 0 to 1, as in
    /// RepRapFirmware (255 by default); a digital fan is on for anything above 0. A temperature controlled fan
    /// (<see cref="IoDevice.TemperatureControl"/>) is skipped with a warning, since only its board sets it.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <param name="on">True for M106, false for M107.</param>
    /// <returns>The command, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> Fan(BindContext context, bool on)
    {
        double index = context.Number("P", 0);
        if (index < 0 || index != Math.Floor(index) || index > uint.MaxValue)
            return context.Error($"P must be a fan number, not {index}");
        IoDeviceKey key = new(IoDeviceType.Fan, (uint)index);
        if (context.State.Entities.IoDevices.TryGetValue(key, out IoDevice controlled) && controlled.TemperatureControl is not null)
            return Skip(context, $"{key} '{controlled.Name}' is temperature controlled, so only its board sets it");

        double value = 0;
        if (on)
        {
            double s = context.Number("S", 255);
            value = s > 1 ? s / 255 : s;
            if (!double.IsFinite(value) || value < 0 || value > 1)
                return context.Error($"S must be from 0 to 255 (or 0 to 1), not {s}");
            if (context.State.Entities.IoDevices.TryGetValue(key, out IoDevice device) && device.IsDigital)
                value = value > 0 ? 1 : 0;
        }
        return One(new SetPinOutputQueueableCommand(key, value, context.Source));
    }

    /// <summary>
    /// <c>M204</c>: a <see cref="SetMoveAccelerationCommand"/>. S sets both accelerations, P and T each one.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The command, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> SetAcceleration(BindContext context)
    {
        Acceleration? print = null, travel = null;
        if (context.Has("S"))
        {
            Result<Acceleration> both = context.Quantity<Acceleration>("S");
            if (both.IsError)
                return both.Exception;
            print = travel = both.Value;
        }
        if (context.Has("P"))
        {
            Result<Acceleration> value = context.Quantity<Acceleration>("P");
            if (value.IsError)
                return value.Exception;
            print = value.Value;
        }
        if (context.Has("T"))
        {
            Result<Acceleration> value = context.Quantity<Acceleration>("T");
            if (value.IsError)
                return value.Exception;
            travel = value.Value;
        }
        return One(new SetMoveAccelerationCommand(print, travel, context.Source));
    }

    /// <summary>
    /// <c>M220</c>: a <see cref="SetSpeedFactorQueueableCommand"/> of S percent.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The command, or a skipped command without S.</returns>
    private static Result<IReadOnlyList<ICommand>> SetSpeedFactor(BindContext context) =>
        context.Has("S")
            ? One(new SetSpeedFactorQueueableCommand(context.Number("S", 100) / 100, context.Source))
            : Skip(context, "it has no S");

    /// <summary>
    /// <c>T</c> (<c>TOOL_CHANGE</c>): calls the supported <see cref="SupportedScripts.TOOL_CHANGE"/> script with the
    /// tool's number (<c>TOOL</c>, −1 for none, or the tool named by <c>NAME</c>), which runs the tool change hooks. On a
    /// machine with no tools it is skipped (slicers write <c>T0</c> for machines with one extruder).
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The call, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> ChangeTool(BindContext context)
    {
        IImmutableDictionary<uint, Tool> tools = context.State.Entities.Tools;
        if (context.Has("TOOL") == context.Has("NAME"))
            return context.Error("give a tool number (T1, or TOOL) or a NAME, not both or neither");
        if (tools.Count <= 0)
            return Skip(context, $"machine '{context.State.Name}' has no tools");

        double number;
        if (context.Has("NAME"))
        {
            Result<string> name = context.Text("NAME");
            if (name.IsError)
                return name.Exception;
            List<Tool> named = [.. tools.Values.Where(tool => tool.Name.Equals(name.Value, StringComparison.OrdinalIgnoreCase))];
            if (named.Count != 1)
                return context.Error(named.Count <= 0
                    ? $"machine '{context.State.Name}' has no tool named '{name.Value}'"
                    : $"machine '{context.State.Name}' has {named.Count} tools named '{name.Value}'");
            number = named[0].Id;
        }
        else
        {
            number = context.Number("TOOL", double.NaN);
            if (number < -1 || number != Math.Floor(number) || number > uint.MaxValue)
                return context.Error($"the tool must be a tool number or -1, not {context.Command.Parameter("TOOL")}");
            if (number >= 0 && !tools.ContainsKey((uint)number))
                return context.Error($"machine '{context.State.Name}' has no tool {(uint)number}");
        }
        return One(new RunScriptCommand(SupportedScripts.TOOL_CHANGE,
            ImmutableDictionary<string, object>.Empty.Add("Tool", number), context.Source));
    }

    /// <summary>
    /// <c>G10</c>: with <c>P</c> and axis words, a <see cref="SetToolOffsetCommand"/> for tool P (RepRapFirmware). The
    /// other uses of G10 aren't supported and are skipped: firmware retraction (no P), tool temperatures (S, R) and work
    /// coordinate systems (L).
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The command, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> SetToolOffsetG10(BindContext context)
    {
        if (context.Has("L"))
            return Unsupported(context);
        if (!context.Has("P"))
            return Unsupported(context);
        if (context.Has("S") || context.Has("R"))
            return context.Command.AxisWords.Count > 0
                ? context.Error("set a tool's offset and its temperatures on separate lines; tool temperatures aren't supported (use M104 T)")
                : Unsupported(context);
        if (context.GivenTool("P", out Tool? tool) is ArgumentException invalid)
            return invalid;
        return SetToolOffset(context, tool!);
    }

    /// <summary>
    /// <c>M218</c>: a <see cref="SetToolOffsetCommand"/> for tool T, or the active tool (Marlin's hotend offset).
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The command, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> SetToolOffsetM218(BindContext context)
    {
        if (context.GivenTool("T", out Tool? given) is ArgumentException invalid)
            return invalid;
        if ((given ?? context.State.ActiveTool) is not Tool tool)
            return context.Error("give the tool with T: no tool is active");
        return SetToolOffset(context, tool);
    }

    /// <summary>
    /// A <see cref="SetToolOffsetCommand"/> for a tool to the axis words' values, which must be of linear axes. A word
    /// without a value is an error; with no words the command is skipped.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <param name="tool">The tool.</param>
    /// <returns>The command, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> SetToolOffset(BindContext context, Tool tool)
    {
        Result<IReadOnlyList<BoundAxis>> axes = context.Axes();
        if (axes.IsError)
            return axes.Exception;
        if (axes.Value!.Count <= 0)
            return Skip(context, "it has no axes to offset");
        foreach (BoundAxis axis in axes.Value)
        {
            if (!axis.IsLinear)
                return context.Error($"axis {axis.Name} is rotational, and tool offsets are along linear axes");
            if (!axis.HasValue)
                return context.Error($"axis {axis.Name} needs an offset");
        }
        return One(new SetToolOffsetCommand(tool.Id,
            axes.Value.ToImmutableDictionary(axis => axis.AxisId, axis => axis.Linear), context.Source));
    }

    /// <summary>
    /// <c>M290</c>: babysteps linear axes that each drive one actuator (of a <see cref="KinematicsLinear"/>,
    /// <see cref="KinematicsCartesian3D"/> or <see cref="KinematicsExtruder"/>) by the axis words' distances, with a
    /// <see cref="BabystepQueueableCommand"/> each.
    /// </summary>
    /// <param name="context">The command.</param>
    /// <returns>The commands, or why it doesn't bind.</returns>
    private static Result<IReadOnlyList<ICommand>> Babystep(BindContext context)
    {
        Result<IReadOnlyList<BoundAxis>> axes = context.Axes();
        if (axes.IsError)
            return axes.Exception;
        if (axes.Value!.Count <= 0)
            return Skip(context, "it has no axes to babystep");

        CompositeKinematicSystem system = context.State.MotionSystem.CompositeKinematicSystem;
        List<ICommand> commands = [];
        foreach (BoundAxis axis in axes.Value)
        {
            if (!axis.IsLinear || system.FindKinematicsOfAxis(axis.AxisId, true) is not { } found ||
                found.Kinematics is not (KinematicsLinear or KinematicsCartesian3D or KinematicsExtruder))
                return context.Error($"axis {axis.Name} doesn't drive one actuator of its own, so it can't be babystepped");
            int index = system.AxisIdsLinear.IndexOf(axis.AxisId) - found.FirstAxisLinear;
            IActuatorLinear actuator = system.ActuatorsLinear[found.FirstActuatorLinear + index];
            commands.Add(new BabystepQueueableCommand(BabystepImmediateCommand.Linear(actuator.Id, axis.Linear), context.Source));
        }
        return commands;
    }
}
