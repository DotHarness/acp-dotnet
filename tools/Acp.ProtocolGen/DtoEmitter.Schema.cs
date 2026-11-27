using System.Text.Json;
using System.Text.Json.Nodes;

namespace Acp.ProtocolGen;

public static partial class DtoEmitter
{
    private sealed partial class Emitter
    {
        private static readonly HashSet<string> Formats = new(StringComparer.Ordinal)
        {
            "double", "int32", "int64", "uint16", "uint32", "uint64", "uri", "date-time"
        };

        private static readonly HashSet<string> Annotations = new(StringComparer.Ordinal)
        {
            "description", "title", "default", "discriminator", "x-side", "x-method", "x-state", "x-scope",
            "x-docs-ignore", "format", "contentEncoding", "x-deserialize-default-on-error",
            "x-deserialize-default-on-null", "x-deserialize-skip-invalid-items"
        };

        private void ValidateSchema(JsonNode schema, string path)
        {
            if (schema.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                return;
            if (schema is not JsonObject obj)
                throw Fail(path, "schema must be an object or boolean");
            foreach (var (key, value) in obj)
            {
                if (!Keywords.Contains(key))
                    throw Fail(path, $"unsupported schema keyword '{key}'");
                switch (key)
                {
                    case "$ref":
                        Resolve(value, path);
                        break;
                    case "type":
                        foreach (var type in value is JsonArray array ? array.AsEnumerable() : [value])
                            if (ReadString(type) is not ("object" or "array" or "string" or "integer" or "number" or "boolean" or "null"))
                                throw Fail(path, $"unsupported schema type '{type}'");
                        break;
                    case "format" when ReadString(value) is not { } format || !Formats.Contains(format):
                        throw Fail(path, $"unsupported format '{value}'");
                    case "contentEncoding" when ReadString(value) != "base64":
                        throw Fail(path, $"unsupported content encoding '{value}'");
                    case "unevaluatedProperties" when value?.GetValueKind() != JsonValueKind.True:
                        throw Fail(path, "only an unrestricted unevaluatedProperties is supported");
                    case "properties":
                        if (value is not JsonObject properties)
                            throw Fail(path, "properties must be an object");
                        foreach (var (name, field) in properties)
                            ValidateSchema(field ?? throw Fail(path, $"null schema for '{name}'"), path + "." + name);
                        break;
                    case "allOf" or "anyOf" or "oneOf":
                        if (value is not JsonArray choices || choices.Count == 0)
                            throw Fail(path, $"{key} must be a nonempty array");
                        for (var index = 0; index < choices.Count; index++)
                            ValidateSchema(choices[index] ?? throw Fail(path, $"null schema for '{key}'"), path + "." + key + "[" + index + "]");
                        break;
                    case "additionalProperties" or "propertyNames" or "if" or "then" or "not" or "items":
                        ValidateSchema(value ?? throw Fail(path, $"null schema for '{key}'"), path + "." + key);
                        break;
                }
            }
        }

        private string Resolve(JsonNode? value, string path)
        {
            const string prefix = "#/$defs/";
            var reference = ReadString(value);
            if (reference is null || !reference.StartsWith(prefix, StringComparison.Ordinal)
                || !_definitions.ContainsKey(reference[prefix.Length..]))
                throw Fail(path, $"unresolved reference '{reference}'");
            return reference[prefix.Length..];
        }

        private string? SimpleReference(JsonNode schema)
        {
            if (schema is not JsonObject obj)
                return null;
            var significant = obj.Where(pair => !Annotations.Contains(pair.Key)).ToArray();
            if (significant.Length != 1)
                return null;
            return significant[0] switch
            {
                { Key: "$ref", Value: var reference } => Resolve(reference, "reference"),
                { Key: "allOf", Value: JsonArray { Count: 1 } allOf } when allOf[0] is { } inner => SimpleReference(inner),
                _ => null
            };
        }

        private static bool IsAnyJson(JsonNode schema) => schema.GetValueKind() == JsonValueKind.True
            || schema is JsonObject obj && obj.All(pair => Annotations.Contains(pair.Key));

        private static string? PrimitiveKind(JsonNode schema)
        {
            if (schema is not JsonObject obj)
                return null;
            if (ReadString(obj["type"]) is { } direct)
                return direct;
            if (obj.TryGetPropertyValue("const", out var constant))
                return constant?.GetValueKind() switch
                {
                    JsonValueKind.String => "string",
                    JsonValueKind.True or JsonValueKind.False => "boolean",
                    JsonValueKind.Number => "integer",
                    null or JsonValueKind.Null => "null",
                    _ => null
                };
            return null;
        }

        private static bool HasConstant(JsonNode value) => value is JsonObject obj && obj.ContainsKey("const");

        private bool IsObject(JsonNode schema)
        {
            if (schema is not JsonObject obj)
                return false;
            if (PrimitiveKind(schema) == "object" || obj.ContainsKey("properties"))
                return true;
            if (obj["$ref"] is { } reference)
                return IsObject(_definitions[Resolve(reference, "object")]);
            return obj["allOf"] is JsonArray allOf && allOf.Any(part => part is not null && IsObject(part));
        }

        private static bool IsMap(JsonNode schema) => schema is JsonObject obj
            && PrimitiveKind(schema) == "object"
            && !obj.ContainsKey("properties") && !obj.ContainsKey("allOf");

        private IEnumerable<JsonObject> ObjectParts(JsonNode schema)
        {
            if (schema is not JsonObject obj)
                throw Fail("object", $"invalid composition: {schema.ToJsonString()}");
            if (obj["$ref"] is { } reference)
                foreach (var part in ObjectParts(_definitions[Resolve(reference, "object")]))
                    yield return part;
            if (obj["allOf"] is JsonArray allOf)
                foreach (var inner in allOf)
                    foreach (var part in ObjectParts(inner!))
                        yield return part;
            yield return obj;
        }

        private static bool SingleNullable(JsonNode schema, out JsonNode? inner)
        {
            inner = null;
            if (schema is not JsonObject obj)
                return false;
            if (obj["type"] is JsonArray { Count: 2 } types && types.Any(item => ReadString(item) == "null"))
            {
                var clone = (JsonObject)obj.DeepClone();
                clone["type"] = types.First(item => ReadString(item) != "null")?.DeepClone();
                inner = clone;
                return true;
            }
            if (obj["anyOf"] is JsonArray { Count: 2 } options
                && options.Count(item => item is not null && PrimitiveKind(item) == "null") == 1
                && obj.All(pair => pair.Key == "anyOf" || Annotations.Contains(pair.Key)))
            {
                inner = options.Single(item => item is not null && PrimitiveKind(item) != "null");
                return true;
            }
            return false;
        }

        private static bool TryLiteralSet(JsonNode schema, out Clr scalar, out IReadOnlyList<JsonNode> literals)
        {
            scalar = Raw;
            literals = [];
            if (schema is not JsonObject obj || obj.Any(pair => pair.Key is not ("anyOf" or "oneOf") && !Annotations.Contains(pair.Key)))
                return false;
            if ((obj["oneOf"] ?? obj["anyOf"]) is not JsonArray choices || choices.Count == 0)
                return false;
            var first = choices[0];
            if (first is null)
                return false;
            var kind = PrimitiveKind(first);
            if (kind is not ("string" or "integer")
                || choices.Any(arm => arm is null || PrimitiveKind(arm) != kind
                    || arm is not JsonObject branch || branch.Any(pair => pair.Key is not ("type" or "const") && !Annotations.Contains(pair.Key)))
                || !choices.Any(arm => arm is not null && HasConstant(arm)))
                return false;
            scalar = kind == "string" ? String : Integer(choices.Select(arm => ReadString(arm!["format"])).FirstOrDefault(f => f is not null));
            literals = choices.Where(arm => arm is not null && HasConstant(arm)).Select(arm => arm!["const"]!).ToArray();
            return true;
        }

        private bool Split(JsonNode schema, out IReadOnlyList<JsonNode> alternatives, out bool exclusive)
        {
            alternatives = [];
            exclusive = false;
            if (schema is not JsonObject obj)
                return false;
            var keyword = obj["oneOf"] is JsonArray ? "oneOf" : "anyOf";
            if (obj[keyword] is JsonArray choices)
            {
                var common = (JsonObject)obj.DeepClone();
                common.Remove(keyword);
                common.Remove("discriminator");
                alternatives = choices.Select(arm => Compose(common, arm!)).ToArray();
                exclusive = keyword == "oneOf";
                return true;
            }

            if (SimpleReference(schema) is not null || obj["allOf"] is not JsonArray allOf)
                return false;

            // Composite objects may add fields to a referenced union. Expand only the
            // intersection's union axis, never property-level references.
            for (var index = 0; index < allOf.Count; index++)
            {
                var part = allOf[index]!;
                var expanded = SimpleReference(part) is { } reference ? _definitions[reference] : part;
                if (!Split(expanded, out var arms, out exclusive))
                    continue;
                var variants = new List<JsonNode>();
                foreach (var arm in arms)
                {
                    var copy = (JsonObject)obj.DeepClone();
                    ((JsonArray)copy["allOf"]!)[index] = arm.DeepClone();
                    variants.Add(copy);
                }
                alternatives = variants;
                return true;
            }
            return false;
        }

        private static JsonNode Compose(JsonNode left, JsonNode right)
        {
            if (left is JsonObject obj && obj.All(pair => Annotations.Contains(pair.Key)))
                return right;
            return new JsonObject { ["allOf"] = new JsonArray(left.DeepClone(), right.DeepClone()) };
        }

        private int Shape(JsonNode schema)
        {
            var compact = Strip(schema).ToJsonString();
            if (!_shapes.TryGetValue(compact, out var index))
            {
                index = _shapes.Count;
                _shapes.Add(compact, index);
            }
            return index;
        }

        private static JsonNode Strip(JsonNode schema)
        {
            if (schema is not JsonObject obj)
                return schema.DeepClone();
            var result = new JsonObject();
            foreach (var (key, node) in obj)
            {
                if (key is "description" or "title" or "x-side" or "x-method" or "x-state" or "x-scope"
                    or "x-docs-ignore" or "discriminator" or "contentEncoding")
                    continue;
                result[key] = key switch
                {
                    "properties" when node is JsonObject properties =>
                        new JsonObject(properties.Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, Strip(pair.Value!)))),
                    "allOf" or "anyOf" or "oneOf" when node is JsonArray choices =>
                        new JsonArray(choices.Select(item => Strip(item!)).ToArray<JsonNode?>()),
                    "items" or "additionalProperties" or "propertyNames" or "if" or "then" or "not" when node is not null =>
                        Strip(node),
                    _ => node?.DeepClone()
                };
            }
            return result;
        }
    }
}
