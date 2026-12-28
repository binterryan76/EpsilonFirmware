using System.Collections.Immutable;
using System.Reflection;
using UnitsNet;

namespace EpsilonCore.Scripting;

/// <summary>
/// The scripts that ship with EpsilonCore: their code lives in <c>EpsilonCore/Scripts</c>, which isn't compiled with
/// the library but embedded in it, and the script runner compiles them on startup. The engine registers them on every
/// machine (see <see cref="IScriptRunner.SupportedScripts"/>); a machine overrides one by adding its own script with the
/// same name, like Klipper's <c>homing_override</c>.
/// </summary>
public static class SupportedScripts
{
    /// <summary>
    /// The name of the homing script: homes the named axes (<c>Axes</c>, such as "X Y"), or every axis that has an
    /// endstop.
    /// </summary>
    public const string HOME = "Home";

    /// <summary>
    /// The name of the bed mesh probing script: probes a grid with a Z probe and builds the mesh.
    /// </summary>
    public const string PROBE_MESH = "ProbeMesh";

    /// <summary>
    /// The name of the tool change script: changes to tool <c>Tool</c> (−1 for none) through the tool change hooks,
    /// <see cref="TOOL_FREE"/>, <see cref="TOOL_PRE"/> and <see cref="TOOL_POST"/>. G-code's <c>T</c> calls it.
    /// </summary>
    public const string TOOL_CHANGE = "ToolChange";

    /// <summary>
    /// The tool change hook that frees the old tool (RepRapFirmware's <c>tfree</c>): <see cref="TOOL_CHANGE"/> calls
    /// <c>ToolFree0</c> for tool 0 if it is registered, otherwise <c>ToolFree</c> with the tool as its <c>Tool</c>
    /// argument (if it declares one), otherwise nothing.
    /// </summary>
    public const string TOOL_FREE = "ToolFree";

    /// <summary>
    /// The tool change hook called before the new tool becomes active (<c>tpre</c>), looked up like
    /// <see cref="TOOL_FREE"/>.
    /// </summary>
    public const string TOOL_PRE = "ToolPre";

    /// <summary>
    /// The tool change hook called after the new tool has become active (<c>tpost</c>), looked up like
    /// <see cref="TOOL_FREE"/>.
    /// </summary>
    public const string TOOL_POST = "ToolPost";

    /// <summary>
    /// Every supported script, read from the embedded resources, with its estimate (see
    /// <see cref="SupportedScriptCommands"/>).
    /// </summary>
    public static IReadOnlyList<ScriptDefinition> All { get; } =
    [
        Load(HOME,
        [
            new("Axes", typeof(string), "The names of the axes to home, separated by spaces or commas; empty for every axis with an endstop", ""),
        ]) with { Estimate = SupportedScriptCommands.EstimateHome },
        Load(PROBE_MESH,
        [
            new("Probe", typeof(double), "Id of the Z probe", 0.0),
            new("MinX", typeof(Length), "X of the first column, where the probe touches the bed", Required: true),
            new("MaxX", typeof(Length), "X of the last column", Required: true),
            new("MinY", typeof(Length), "Y of the first row", Required: true),
            new("MaxY", typeof(Length), "Y of the last row", Required: true),
            new("CountX", typeof(double), "Points per row, at least 2", 3.0),
            new("CountY", typeof(double), "Rows, at least 2", 3.0),
            new("FadeHeight", typeof(Length), "Height over which the mesh's correction fades out; none if left out"),
            new("Clearance", typeof(Length), "The Z to travel at between points", Length.FromMillimeters(5)),
            new("TravelSpeed", typeof(Speed), "The speed of the moves between points", Speed.FromMillimetersPerSecond(50)),
            new("LiftSpeed", typeof(Speed), "The speed of the moves up to the clearance", Speed.FromMillimetersPerSecond(10)),
        ]) with { Estimate = SupportedScriptCommands.EstimateProbeMesh },
        Load(TOOL_CHANGE,
        [
            new("Tool", typeof(double), "The tool number to change to, or -1 for none", Required: true),
        ]) with { Estimate = SupportedScriptCommands.EstimateToolChange },
    ];

    /// <summary>
    /// Reads a supported script's code from the embedded resource <c>EpsilonCore.Scripts.{name}.cs</c>.
    /// </summary>
    /// <param name="name">The script's name, which is also its file name.</param>
    /// <param name="parameters">The parameters it declares.</param>
    /// <returns>The script's definition.</returns>
    /// <exception cref="InvalidOperationException">The resource is missing (a build error).</exception>
    private static ScriptDefinition Load(string name, ImmutableArray<ScriptParameter> parameters)
    {
        string resource = $"EpsilonCore.Scripts.{name}.cs";
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The supported script {resource} isn't embedded in EpsilonCore.");
        using StreamReader reader = new(stream);
        return new ScriptDefinition(name, reader.ReadToEnd(), parameters, $"{name}.cs");
    }
}
