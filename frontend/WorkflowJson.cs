using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nota;

internal static class WorkflowJson
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal static T Read<T>(string json, int maxKiB, string label, int maxDepth) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) throw new FormatException($"The {label} is empty.");
        int maxBytes = maxKiB * 1024;
        if (json.Length > maxBytes || Encoding.UTF8.GetByteCount(json) > maxBytes)
            throw new FormatException($"The {label} exceeds {maxKiB} KiB.");
        try
        {
            using JsonDocument tree = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = maxDepth });
            CheckDuplicateProperties(tree.RootElement);
            return tree.RootElement.Deserialize<T>(Options) ?? throw new FormatException($"Expected a {label} object.");
        }
        catch (JsonException ex) { throw new FormatException($"Invalid {label} JSON. Check fields and value shapes.", ex); }
    }

    private static void CheckDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new FormatException("Workflow JSON contains a repeated property name.");
                CheckDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in element.EnumerateArray()) CheckDuplicateProperties(item);
    }
}
