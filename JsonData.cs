using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CC2Moonraker;

internal static class JsonData
{
    public static JsonObject Object(JsonNode? node, string description) =>
        node as JsonObject ?? throw new BridgeException(400, $"{description} must be a JSON object.");

    public static string RequiredString(JsonObject node, string key) =>
        String(node[key]) is { Length: > 0 } text ? text :
        throw new BridgeException(400, $"Missing or invalid '{key}'.");

    public static string? String(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static double? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number) && double.IsFinite(number)) return number;
        if (value.TryGetValue<string>(out var text) &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            double.IsFinite(number)) return number;
        return null;
    }

    public static int? Integer(JsonNode? node) =>
        Number(node) is { } number && number == Math.Truncate(number) && number is >= int.MinValue and <= int.MaxValue
            ? (int)number : null;

    public static bool? Boolean(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<bool>(out var boolean)) return boolean;
        return String(node) switch { "true" => true, "false" => false, _ => null };
    }

    public static void Merge(JsonObject destination, JsonObject source)
    {
        foreach (var (key, value) in source)
        {
            if (destination[key] is JsonObject existing && value is JsonObject incoming)
                Merge(existing, incoming);
            else
                destination[key] = value?.DeepClone();
        }
    }

    public static JsonObject Filter(JsonObject objects, JsonObject selection)
    {
        var result = new JsonObject();
        foreach (var (name, fields) in selection)
        {
            if (objects[name] is not JsonObject data) continue;
            if (fields is null)
            {
                result[name] = data.DeepClone();
                continue;
            }
            if (fields is not JsonArray requested || requested.Any(field => String(field) is null))
                throw new BridgeException(400, "Object fields must be null or an array of strings.");
            var filtered = new JsonObject();
            foreach (var field in requested)
            {
                var key = String(field)!;
                if (data.ContainsKey(key)) filtered[key] = data[key]?.DeepClone();
            }
            result[name] = filtered;
        }
        return result;
    }

    public static JsonObject ParseObject(string json) =>
        JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject ??
        throw new JsonException("Expected a JSON object.");
}
