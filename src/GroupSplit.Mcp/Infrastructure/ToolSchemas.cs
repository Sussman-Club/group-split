using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Every optional tool parameter was listed as <c>"type": ["string", "null"], "default": null</c>,
/// on every <c>tools/list</c> and so in every conversation (#568). Leaving such a parameter out
/// already binds it to null, so both parts say nothing. An explicit null is still accepted.
/// Properties inside request bodies keep their "null": leaving one of those out can mean
/// something else.
/// </summary>
public static class ToolSchemas
{
    public static JsonElement WithoutNullDefaults(JsonElement schema)
    {
        if (JsonNode.Parse(schema.GetRawText()) is not JsonObject root || root["properties"] is not JsonObject properties)
        {
            return schema;
        }
        foreach (var (_, value) in properties)
        {
            if (value is not JsonObject property || !property.TryGetPropertyValue("default", out var fallback) || fallback is not null)
            {
                continue;
            }
            property.Remove("default");
            if (property["type"] is JsonArray types)
            {
                types.Remove(types.FirstOrDefault(t => t?.GetValue<string>() == "null"));
                if (types.Count == 1)
                {
                    property["type"] = types[0]!.GetValue<string>();
                }
            }
            if (property["enum"] is JsonArray values)
            {
                values.Remove(values.FirstOrDefault(v => v is null));
            }
        }
        return JsonSerializer.SerializeToElement(root);
    }
}
