using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Engine;
using EpsilonCore.Machines;
using EpsilonCore.Scripting;
using System.Collections.Immutable;

namespace EpsilonDesktop.ViewModels;

/// <summary>
/// One button of <see cref="Views.ToolsControl"/>: a tool, or none, and the command that changes to it by calling the
/// supported <see cref="SupportedScripts.TOOL_CHANGE"/> script, as G-code's <c>T</c> does, so its hooks run.
/// </summary>
public partial class ToolButtonViewModel : ObservableObject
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
    /// The tool, or null for the "None" button.
    /// </summary>
    public ToolKey? Tool { get; }

    /// <summary>
    /// The button's text, such as "T1 Right".
    /// </summary>
    [ObservableProperty]
    public partial string Label { get; private set; } = "";

    /// <summary>
    /// True if this is the active tool (or, for "None", if no tool is active). Changing to it would do nothing, so its
    /// button is disabled.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ChangeToolCommand))]
    public partial bool IsActive { get; private set; }

    /// <summary>
    /// Creates the button.
    /// </summary>
    /// <param name="engine">The engine running the machine.</param>
    /// <param name="machineId">Id of the machine queue.</param>
    /// <param name="tool">The tool, or null for none.</param>
    public ToolButtonViewModel(EpsilonEngine engine, uint machineId, ToolKey? tool)
    {
        Engine = engine;
        MachineId = machineId;
        Tool = tool;
    }

    /// <summary>
    /// Updates the button's text and whether its tool is active. Call on the UI thread.
    /// </summary>
    /// <param name="label">The button's text.</param>
    /// <param name="isActive">True if its tool is the active one.</param>
    public void Update(string label, bool isActive)
    {
        Label = label;
        IsActive = isActive;
    }

    /// <summary>
    /// Enqueues a call of the tool change script for this button's tool (−1 for none).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanChangeTool))]
    public void ChangeTool() =>
        Engine.EnqueueCommand(MachineId, new RunScriptCommand(SupportedScripts.TOOL_CHANGE,
            ImmutableDictionary<string, object>.Empty.Add("Tool", Tool is ToolKey key ? (double)key.Id : -1.0),
            CommandSource.UserInterface));

    /// <summary>
    /// True unless this button's tool is already active.
    /// </summary>
    /// <returns>Whether <see cref="ChangeTool"/> can run.</returns>
    private bool CanChangeTool() => !IsActive;
}
