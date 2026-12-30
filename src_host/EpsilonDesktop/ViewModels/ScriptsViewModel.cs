using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Commands.TriggerCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Machines.Events;
using EpsilonCore.Machines.Triggers;
using EpsilonCore.Scripting;
using EpsilonGCodeInterpreter;
using EpsilonScripting;
using GenericHelpers;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// View model for <see cref="Views.ScriptsControl"/>: one <see cref="ScriptRowViewModel"/> per script and G-code macro
/// registered on the machine (<see cref="MachineStatePredicted.Scripts"/>), and a command that registers another from a
/// file.
/// </summary>
public partial class ScriptsViewModel : ObservableObject
{
    /// <summary>
    /// The files <see cref="Register"/> offers: C# scripts and G-code macros.
    /// </summary>
    private const string FILE_FILTER =
        "Scripts and G-code (*.cs;*.gcode;*.gco;*.g)|*.cs;*.gcode;*.gco;*.g|Scripts (*.cs)|*.cs|G-code (*.gcode;*.gco;*.g)|*.gcode;*.gco;*.g|All files (*.*)|*.*";

    /// <summary>
    /// The engine running the machine.
    /// </summary>
    private EpsilonEngine Engine { get; init; }
    /// <summary>
    /// Id of the machine queue shown.
    /// </summary>
    private uint MachineId { get; init; }
    /// <summary>
    /// Compiles the C# scripts registered from a file.
    /// </summary>
    private ScriptRunner ScriptRunner { get; init; }
    /// <summary>
    /// Logger for messages to the user.
    /// </summary>
    private IResultMessageLogger ResultMessageLogger { get; init; }

    /// <summary>
    /// One row per registered script, by name. Changed only on the UI thread.
    /// </summary>
    public ObservableCollection<ScriptRowViewModel> Scripts { get; } = [];

    /// <summary>
    /// Creates the view model and adds a trigger that refreshes it when a resolved command changes the machine's
    /// registered scripts.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="scriptRunner">Compiles the C# scripts registered from a file.</param>
    /// <param name="resultMessageLogger">Logger for messages to the user.</param>
    public ScriptsViewModel(EpsilonEngine engine, uint machineId, ScriptRunner scriptRunner, IResultMessageLogger resultMessageLogger)
    {
        Engine = engine;
        MachineId = machineId;
        ScriptRunner = scriptRunner;
        ResultMessageLogger = resultMessageLogger;

        if (engine.GetMachine(machineId) is { } machine)
            Refresh(machine);

        engine.EnqueueCommand(machineId, new AddTriggerCommand(
            Trigger.On<CommandResolvedEvent>($"{Constants.UI_TRIGGER_PREFIX}Show scripts",
                (e, _) => ScriptsChanged(e.Command.InitialMachine, e.Command.ResultantMachine),
                (_, machine) => Refresh(machine))));
    }

    /// <summary>
    /// Returns true if the registered scripts differ between two machine states. They are immutable, so unchanged
    /// dictionaries are the same instance.
    /// </summary>
    /// <param name="before">The state before a command, or null if unknown.</param>
    /// <param name="after">The state after the command, or null if unknown.</param>
    /// <returns>True if a script was registered or replaced, or if either state is unknown.</returns>
    private static bool ScriptsChanged(MachineStatePredicted? before, MachineStatePredicted? after) =>
        before is null || after is null || !ReferenceEquals(before.Scripts, after.Scripts);

    /// <summary>
    /// Reads the machine's registered scripts, then updates <see cref="Scripts"/> on the UI thread: rows are matched
    /// by name, so arguments being typed in a row are kept.
    /// </summary>
    /// <param name="machine">The machine.</param>
    private void Refresh(Machine machine)
    {
        List<ScriptDefinition> definitions = [.. machine.CurrentState.Scripts.Values
            .OrderBy(definition => definition.Name, StringComparer.OrdinalIgnoreCase)];

        // Called from the trigger thread, so update the bound collection on the UI thread.
        Helpers.RunOnUiThread(() => Apply(definitions));
    }

    /// <summary>
    /// Adds, updates and removes rows to match the definitions. Call on the UI thread.
    /// </summary>
    /// <param name="definitions">The registered scripts, by name.</param>
    private void Apply(IReadOnlyList<ScriptDefinition> definitions)
    {
        for (int i = Scripts.Count - 1; i >= 0; i--)
            if (!definitions.Any(definition => SameName(definition.Name, Scripts[i].Name)))
                Scripts.RemoveAt(i);

        for (int i = 0; i < definitions.Count; i++)
        {
            ScriptDefinition definition = definitions[i];
            ScriptRowViewModel? row = Scripts.FirstOrDefault(row => SameName(row.Name, definition.Name));

            if (row is null)
                Scripts.Insert(Math.Min(i, Scripts.Count), new ScriptRowViewModel(Engine, MachineId, definition, ResultMessageLogger));
            else
                row.Update(definition);
        }
    }

    /// <summary>
    /// Compares script names as the engine does, ignoring case.
    /// </summary>
    /// <param name="first">One name.</param>
    /// <param name="second">The other.</param>
    /// <returns>True if they name the same script.</returns>
    private static bool SameName(string first, string second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Asks for a file and registers it on the machine under its name without the extension (<c>Purge.cs</c> is
    /// <c>Purge</c>), replacing a script of that name, with an <see cref="AddScriptCommand"/> at the end of the queue:
    /// a <c>.gcode</c>, <c>.gco</c> or <c>.g</c> file as a G-code macro, translated now with its macros expanded, and
    /// anything else as a C# script, compiled now. Either way errors are logged before anything is queued. A C# script
    /// registered here declares no parameters and has no run-time estimate.
    /// </summary>
    /// <returns>A task that completes once the file is registered or refused.</returns>
    [RelayCommand]
    private async Task Register()
    {
        OpenFileDialog dialog = new() { Filter = FILE_FILTER, Title = "Register a script or macro" };
        if (dialog.ShowDialog() != true)
            return;

        string path = dialog.FileName;
        string name = Path.GetFileNameWithoutExtension(path);
        // Off the UI thread: Roslyn is slow to start, and a G-code file may be long.
        Result<AddScriptCommand> command = await Task.Run(() => CreateAddScriptCommand(path, name));
        if (command.IsError)
        {
            ResultMessageLogger.Log($"Error: can't register {Path.GetFileName(path)}: {command.Exception.Message}");
            return;
        }

        Engine.EnqueueCommand(MachineId, command.Value!);
        ResultMessageLogger.Log($"Registering {Path.GetFileName(path)} as '{name}'.");
    }

    /// <summary>
    /// Builds the command that registers a file as a script or macro.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="name">The name it is called by.</param>
    /// <returns>The command, or why the file can't be read, doesn't translate or doesn't compile.</returns>
    private Result<AddScriptCommand> CreateAddScriptCommand(string path, string name)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is ".gcode" or ".gco" or ".g")
        {
            Result<string> text = GCodeOptions.Default.Read(path);
            if (text.IsError)
                return text.Exception;
            Result<IReadOnlyList<IUnboundCommand>> commands = GCodeInterpreter.Translate(text.Value!, CommandSource.File(path));
            if (commands.IsError)
                return commands.Exception;

            GCodeScript script = GCodeScript.Create(name, text.Value!, commands.Value!, path);
            if (script.Definition.Validate() is string error)
                return new ArgumentException(error);
            return new AddScriptCommand(script, CommandSource.UserInterface);
        }

        string code;
        try
        {
            code = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return exception;
        }
        return ScriptRunner.CreateAddScriptCommand(name, code, path: path, source: CommandSource.UserInterface);
    }
}
