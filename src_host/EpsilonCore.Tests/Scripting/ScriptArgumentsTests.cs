using EpsilonCore.Commands;
using EpsilonCore.Commands.ScriptCommands;
using EpsilonCore.Machines;
using EpsilonCore.Scripting;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Tests.Scripting;

/// <summary>
/// Tests for <see cref="ScriptArguments"/>, <see cref="ScriptParameter"/> and binding a <see cref="RunScriptCommand"/>.
/// </summary>
public class ScriptArgumentsTests
{
    /// <summary>
    /// A script with a required length, a number with a default and an optional flag.
    /// </summary>
    private static readonly ScriptDefinition Script = new("Purge", "", [
        new("Length", typeof(Length), "How much to purge", Required: true),
        new("Count", typeof(double), "How many times", 2.0),
        new("Wipe", typeof(bool), "Whether to wipe afterwards"),
    ]);

    /// <summary>
    /// Defaults are filled in, names are matched ignoring case, whole numbers become numbers and an optional argument
    /// left out has no value.
    /// </summary>
    [Fact]
    public void ArgumentsGetDefaultsAndMatchIgnoringCase()
    {
        Result<ScriptArguments> bound = ScriptArguments.Bind(Script, new Dictionary<string, object> { ["length"] = Length.FromMillimeters(5) });
        Assert.True(bound.IsSuccess, bound.IsError ? bound.Exception.Message : null);
        ScriptArguments args = bound.Value!;
        Assert.Equal(Length.FromMillimeters(5), args.Get<Length>("LENGTH").Value);
        Assert.Equal(2.0, args.Get<double>("Count").Value);
        Assert.False(args.Has("Wipe"));
        Assert.True(args.Get<bool>("Wipe").IsError);
        Assert.True(args.GetOr("Wipe", true));
        Assert.True(args.Get<Speed>("Length").IsError);

        Result<ScriptArguments> whole = ScriptArguments.Bind(Script, new Dictionary<string, object>
        {
            ["Length"] = Length.FromMillimeters(5),
            ["Count"] = 3,
        });
        Assert.Equal(3.0, whole.Value!.Get<double>("Count").Value);
    }

    /// <summary>
    /// A missing required argument, an unknown one and one of the wrong type or unit are refused.
    /// </summary>
    [Fact]
    public void BadArgumentsAreRefused()
    {
        Assert.True(ScriptArguments.Bind(Script, null).IsError);
        Assert.True(ScriptArguments.Bind(Script, new Dictionary<string, object>
        {
            ["Length"] = Length.FromMillimeters(5),
            ["Speed"] = 3.0,
        }).IsError);
        Assert.True(ScriptArguments.Bind(Script, new Dictionary<string, object> { ["Length"] = Speed.FromMillimetersPerSecond(5) }).IsError);
        Assert.True(ScriptArguments.Bind(Script, new Dictionary<string, object> { ["Length"] = "5mm" }).IsError);
    }

    /// <summary>
    /// A definition with an unsupported parameter type, a default of the wrong type or a parameter declared twice is
    /// invalid.
    /// </summary>
    [Fact]
    public void InvalidDefinitionsAreRefused()
    {
        Assert.Null(Script.Validate());
        Assert.NotNull((Script with { Parameters = [new("Pin", typeof(int), "A pin")] }).Validate());
        Assert.NotNull((Script with { Parameters = [new("Count", typeof(double), "How many", "two")] }).Validate());
        Assert.NotNull((Script with { Parameters = [new("A", typeof(bool), ""), new("a", typeof(bool), "")] }).Validate());
        Assert.NotNull((Script with { Name = " " }).Validate());
    }

    /// <summary>
    /// A call is checked when it is planned: the script must be registered and its arguments must fit.
    /// </summary>
    [Fact]
    public void CallsAreCheckedWhenPlanned()
    {
        MachineStatePredicted empty = TestMachines.Empty();
        QueuedCommand unknown = new RunScriptCommand("Purge").EnqueueCommandSpecific(empty);
        Assert.Equal(ErrorLevel.Error, unknown.ErrorLevel);

        MachineStatePredicted registered = new AddScriptCommand(new FakeCompiledScript(Script)).EnqueueCommandSpecific(empty).ResultantMachine!;
        Assert.Same(Script, registered.Scripts["purge"]);
        Assert.Equal(ErrorLevel.Error, new RunScriptCommand("Purge").EnqueueCommandSpecific(registered).ErrorLevel);
        QueuedCommand call = new RunScriptCommand("PURGE", ImmutableDictionary<string, object>.Empty.Add("Length", Length.FromMillimeters(5)))
            .EnqueueCommandSpecific(registered);
        Assert.Equal(ErrorLevel.Success, call.ErrorLevel);
        Assert.True(call.Command.RequiresZeroVelocity);

        // Registering under a name already used replaces the script.
        ScriptDefinition other = Script with { Code = "// other" };
        MachineStatePredicted replaced = new AddScriptCommand(new FakeCompiledScript(other)).EnqueueCommandSpecific(registered).ResultantMachine!;
        Assert.Same(other, replaced.Scripts["Purge"]);
        Assert.Single(replaced.Scripts);
    }
}
