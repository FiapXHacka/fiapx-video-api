using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using YamlDotNet.RepresentationModel;

namespace FiapX.VideoApi.UnitTests.Contracts;

/// <summary>
/// JSON Schemas of the messages in the copy of <c>fiapx/docs/contracts/asyncapi.yaml</c>. Each message payload becomes a
/// 2020-12 schema whose <c>#/components/schemas/*</c> references point to <c>$defs</c>.
/// </summary>
internal static class AsyncApiContract
{
    private static readonly Lazy<JsonObject> Document = new(Load);

    public static EvaluationResults Validate(string messageName, string json)
    {
        var schema = JsonSchema.FromText(SchemaFor(messageName).ToJsonString());
        using var instance = JsonDocument.Parse(json);
        return schema.Evaluate(instance.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });
    }

    public static string Describe(EvaluationResults results) => string.Join(
        Environment.NewLine,
        (results.Details ?? []).Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation}: {e.Value}")));

    private static JsonObject SchemaFor(string messageName)
    {
        var components = Document.Value["components"]!;
        var payload = components["messages"]![messageName]?["payload"]
            ?? throw new ArgumentException($"Message {messageName} is not in the contract.", nameof(messageName));
        var schema = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$defs"] = components["schemas"]!.DeepClone(),
        };
        foreach (var (key, value) in payload.AsObject())
        {
            schema[key] = value?.DeepClone();
        }

        return (JsonObject)JsonNode.Parse(schema.ToJsonString().Replace("#/components/schemas/", "#/$defs/", StringComparison.Ordinal))!;
    }

    private static JsonObject Load()
    {
        var yaml = new YamlStream();
        using (var reader = new StreamReader(Path.Combine(AppContext.BaseDirectory, "Contracts", "asyncapi.yaml")))
        {
            yaml.Load(reader);
        }

        return (JsonObject)ToJson(yaml.Documents[0].RootNode)!;
    }

    // Plain scalars keep their YAML type (numbers, booleans, null), so keywords like "minimum: 1" stay numbers.
    private static JsonNode? ToJson(YamlNode node) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Select(c =>
            KeyValuePair.Create(((YamlScalarNode)c.Key).Value!, ToJson(c.Value)))),
        YamlSequenceNode seq => new JsonArray(seq.Children.Select(ToJson).ToArray()),
        YamlScalarNode { Style: YamlDotNet.Core.ScalarStyle.Plain } s => Plain(s.Value),
        YamlScalarNode s => JsonValue.Create(s.Value),
        _ => throw new NotSupportedException(node.GetType().Name),
    };

    private static JsonValue? Plain(string? value) => value switch
    {
        null or "null" or "~" => null,
        "true" => JsonValue.Create(true),
        "false" => JsonValue.Create(false),
        _ when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => JsonValue.Create(l),
        _ when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => JsonValue.Create(d),
        _ => JsonValue.Create(value),
    };
}
