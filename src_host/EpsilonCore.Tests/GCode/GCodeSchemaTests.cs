using EpsilonGCodeInterpreter.Binding;
using EpsilonGCodeInterpreter.Schema;
using GenericHelpers;
using Json.Schema;
using System.Text.Json;

namespace EpsilonCore.Tests.GCode;

/// <summary>
/// The embedded G-code schema: it loads, matches the JSON Schema of its format, pairs with the binders both ways and
/// lists exactly the clashes it has.
/// </summary>
public class GCodeSchemaTests
{
    /// <summary>
    /// The schema loads and checks itself (units map to UnitsNet units, unit types and default units exist, names are
    /// unique).
    /// </summary>
    [Fact]
    public void SchemaLoads()
    {
        Result<GCodeSchema> schema = GCodeSchema.Load(GCodeSchema.ReadResource(GCodeSchema.SCHEMA_RESOURCE));

        Assert.True(schema.IsSuccess, schema.IsError ? schema.Exception.Message : "");
        Assert.NotNull(schema.Value!.FindCommand("G1"));
        Assert.Same(schema.Value.FindCommand("g1"), schema.Value.FindCommand("MOVE"));
    }

    /// <summary>
    /// The schema matches the JSON Schema that describes its format.
    /// </summary>
    [Fact]
    public void SchemaMatchesItsFormat()
    {
        JsonSchema format = JsonSchema.FromText(GCodeSchema.ReadResource(GCodeSchema.FORMAT_RESOURCE));
        using JsonDocument schema = JsonDocument.Parse(GCodeSchema.ReadResource(GCodeSchema.SCHEMA_RESOURCE), new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });

        EvaluationResults results = format.Evaluate(schema.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });

        Assert.True(results.IsValid, string.Join("\n", (results.Details ?? []).Where(detail => detail.Errors is not null)
            .SelectMany(detail => detail.Errors!.Select(error => $"{detail.InstanceLocation}: {error.Value}"))));
    }

    /// <summary>
    /// A schema with a typo is refused by its format and when loaded.
    /// </summary>
    [Fact]
    public void SchemaWithAnUnknownPropertyIsRefused()
    {
        string json = GCodeSchema.ReadResource(GCodeSchema.SCHEMA_RESOURCE).Replace("\"takesAxes\": true", "\"takesAxis\": true");

        Assert.True(GCodeSchema.Load(json).IsError);
    }

    /// <summary>
    /// Only a one-letter command can have a number parameter, and it must be one of its number parameters.
    /// </summary>
    [Fact]
    public void NumberParametersAreChecked()
    {
        string json = GCodeSchema.ReadResource(GCodeSchema.SCHEMA_RESOURCE);

        Assert.True(GCodeSchema.Load(json.Replace("\"numberParameter\": \"TOOL\"", "\"numberParameter\": \"NAME\"")).IsError);
        Assert.True(GCodeSchema.Load(json.Replace("\"name\": \"T\", \"aliases\": [\"TOOL_CHANGE\"]", "\"name\": \"TC\", \"aliases\": [\"TOOL_CHANGE\"]")).IsError);
    }

    /// <summary>
    /// Every supported command in the schema has a binder, and every binder a command in the schema.
    /// </summary>
    [Fact]
    public void EveryCommandHasABinderAndEveryBinderACommand()
    {
        GCodeSchema schema = GCodeSchema.Default;

        Assert.DoesNotContain(schema.Commands, command => Binders.For(command) is null);
        Assert.DoesNotContain(Binders.ByCommand.Keys, name => schema.FindCommand(name) is not { Unsupported: false });
    }

    /// <summary>
    /// The clashes listed in the schema are exactly the ones it has.
    /// </summary>
    [Fact]
    public void EveryClashIsIdentified()
    {
        GCodeSchema schema = GCodeSchema.Default;

        Assert.Equal(schema.FindClashes().ToHashSet(), schema.Clashes.ToHashSet());
    }

    /// <summary>
    /// A parameter that may be given without a value and is named like one of its command's units is a clash, which a
    /// schema must list.
    /// </summary>
    [Fact]
    public void AnUnlistedClashIsFound()
    {
        string json = GCodeSchema.ReadResource(GCodeSchema.SCHEMA_RESOURCE).Replace(
            "{ \"name\": \"S\", \"aliases\": [\"TIME\"], \"unitType\": \"Duration\"",
            "{ \"name\": \"S\", \"aliases\": [\"TIME\"], \"valueMode\": \"VALUE_OPTIONAL\", \"unitType\": \"Duration\"");
        Result<GCodeSchema> schema = GCodeSchema.Load(json);

        Assert.True(schema.IsSuccess, schema.IsError ? schema.Exception.Message : "");
        Assert.Contains(new ClashDefinition("G4", "s", "S"), schema.Value!.FindClashes());
    }
}
