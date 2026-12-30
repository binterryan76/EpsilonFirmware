using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Display;
using EpsilonCore.Engine;
using EpsilonCore.Scripting;
using GenericHelpers;
using EpsilonDesktop.Views;
using System.Collections.Immutable;
using System.Windows;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// One row of <see cref="Views.ScriptsControl"/>: a registered script or G-code macro and a button that calls it with a
/// <see cref="RunScriptCommand"/> from the user interface, first asking for its parameters' values in a
/// <see cref="RunScriptWindow"/> if it has any.
/// </summary>
public partial class ScriptRowViewModel : ObservableObject
{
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
    /// The file it came from, if any, and how many parameters it asks for, shown as the name's tooltip.
    /// </summary>
    [ObservableProperty]
    public partial string DetailsText { get; private set; } = "";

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
        string parameters = definition.Parameters.Length switch
        {
            0 => "No parameters",
            1 => "Asks for 1 parameter when run",
            int count => $"Asks for {count} parameters when run",
        };
        DetailsText = definition.Path is string path ? $"{parameters}. From {path}" : parameters;
    }

    /// <summary>
    /// Calls the script at the end of the machine's queue. A script with parameters first opens a
    /// <see cref="RunScriptWindow"/> for their values, which checks them, so nothing is queued if it is cancelled.
    /// </summary>
    [RelayCommand]
    private void Run()
    {
        ImmutableDictionary<string, object> arguments = ImmutableDictionary<string, object>.Empty;
        if (Definition.Parameters.Length > 0)
        {
            RunScriptViewModel viewModel = new(Definition);
            RunScriptWindow window = new(viewModel) { Owner = Application.Current.MainWindow };
            if (window.ShowDialog() != true)
                return;
            arguments = viewModel.ReadArguments;
        }

        Engine.EnqueueCommand(MachineId, new RunScriptCommand(Name, arguments, CommandSource.UserInterface));
    }
}
