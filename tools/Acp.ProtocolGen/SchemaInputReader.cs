using System.Text.Json;

namespace Acp.ProtocolGen;

public sealed record SchemaInput(int ProtocolVersion, IReadOnlyList<string> Definitions, IReadOnlyList<InputMethod> Methods);

public sealed record InputMethod(string Lane, string Name);

public static class SchemaInputReader
{
    public static SchemaInput Read(string schemaPath, string metadataPath)
    {
        using var schema = ReadDocument(schemaPath);
        using var metadata = ReadDocument(metadataPath);
        var schemaRoot = RequireObject(schema.RootElement, "Schema");
        var metadataRoot = RequireObject(metadata.RootElement, "Metadata");

        if (!metadataRoot.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var protocolVersion)
            || protocolVersion is not (1 or 2))
        {
            throw new InvalidDataException("Metadata version must be 1 or 2.");
        }

        var definitions = ReadDefinitions(GetRequiredObject(schemaRoot, "$defs"));
        var methods = new List<InputMethod>();
        AppendMethods(methods, GetRequiredObject(metadataRoot, "agentMethods"), "agent");
        AppendMethods(methods, GetRequiredObject(metadataRoot, "clientMethods"), "client");
        AppendMethods(methods, GetRequiredObject(metadataRoot, "protocolMethods"), "protocol");
        if (metadataRoot.TryGetProperty("proxyMethods", out var proxyMethods))
            AppendMethods(methods, RequireObject(proxyMethods, "proxyMethods"), "proxy");

        return new SchemaInput(protocolVersion, definitions, methods.ToArray());
    }

    private static JsonDocument ReadDocument(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    private static string[] ReadDefinitions(JsonElement definitions)
    {
        var names = new List<string>();
        foreach (var definition in definitions.EnumerateObject())
        {
            if (definition.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException($"Definition '{definition.Name}' must be an object or boolean schema.");

            names.Add(definition.Name);
        }

        names.Sort(StringComparer.Ordinal);
        return names.ToArray();
    }

    private static void AppendMethods(List<InputMethod> methods, JsonElement section, string lane)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var method in section.EnumerateObject())
        {
            if (method.Value.ValueKind != JsonValueKind.String || method.Value.GetString() is not { } name
                || string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidDataException($"Method '{method.Name}' in the '{lane}' lane must have a nonempty wire name.");
            }

            if (!names.Add(name))
                throw new InvalidDataException($"Duplicate wire method '{name}' in the '{lane}' lane.");
        }

        foreach (var name in names)
            methods.Add(new InputMethod(lane, name));
    }

    private static JsonElement GetRequiredObject(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value)
            ? RequireObject(value, name)
            : throw new InvalidDataException($"Missing required object '{name}'.");

    private static JsonElement RequireObject(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object
            ? value
            : throw new InvalidDataException($"'{name}' must be a JSON object.");
}
