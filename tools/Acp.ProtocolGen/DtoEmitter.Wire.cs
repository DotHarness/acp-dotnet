using System.Text;

namespace Acp.ProtocolGen;

public static partial class DtoEmitter
{
    private sealed partial class Emitter
    {
        private void EmitWire(StringBuilder output)
        {
            output.AppendLine("""
                [JsonConverter(typeof(AcpJsonNull.WireConverter))]
                public readonly struct AcpJsonNull
                {
                    public sealed class WireConverter : JsonConverter<AcpJsonNull>
                    {
                        public override bool HandleNull => true;

                        public override AcpJsonNull Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
                        {
                            if (reader.TokenType != JsonTokenType.Null)
                                throw new JsonException("Expected JSON null.");
                            return default;
                        }

                        public override void Write(Utf8JsonWriter writer, AcpJsonNull value, JsonSerializerOptions options) =>
                            writer.WriteNullValue();
                    }
                }

                internal static class AcpDtoWire
                {
                    private static readonly JsonElement EmptyArray = Parse("[]");
                    private static readonly JsonElement EmptyObject = Parse("{}");
                    private static readonly JsonElement Null = Parse("null");

                """);
            output.AppendLine("    private static readonly JsonElement[] Shapes =");
            output.AppendLine("    [");
            foreach (var (schema, _) in _shapes)
                output.Append("        Parse(").Append(Literal(schema)).AppendLine("),");
            output.AppendLine("    ];").AppendLine();

            output.AppendLine("    private static readonly Dictionary<string, JsonElement> Definitions = new(StringComparer.Ordinal)");
            output.AppendLine("    {");
            foreach (var (name, schema) in _definitions)
                output.Append("        [").Append(Literal(name)).Append("] = Parse(").Append(Literal(Strip(schema).ToJsonString())).AppendLine("),");
            output.AppendLine("    };").AppendLine();
            output.AppendLine(WireImplementation.Replace("AcpJsonContext.", GetContextName(_namespace) + ".", StringComparison.Ordinal));
        }

        private const string WireImplementation = """
                private static JsonElement Parse(string json)
                {
                    using var document = JsonDocument.Parse(json);
                    return document.RootElement.Clone();
                }

                private static JsonTypeInfo<T> Info<T>(JsonSerializerOptions options) =>
                    (JsonTypeInfo<T>)(options.GetTypeInfo(typeof(T)));

                internal static T Read<T>(JsonElement value, JsonSerializerOptions options, bool nullable = false) =>
                    nullable && value.ValueKind == JsonValueKind.Null ? default! : value.Deserialize(Info<T>(options))!;

                internal static JsonElement Element<T>(T value, JsonSerializerOptions options) =>
                    value is null ? Null : JsonSerializer.SerializeToElement(value, Info<T>(options));

                internal static T Required<T>(JsonElement value, string key, int shape, JsonSerializerOptions options, bool nullable = false)
                {
                    if (!value.TryGetProperty(key, out var field))
                        throw new JsonException($"Missing required property '{key}'.");

                    if (!Normalize(ref field, Shapes[shape], required: true, options))
                        throw new JsonException($"Invalid value for required property '{key}'.");

                    return Read<T>(field, options, nullable);
                }

                internal static global::DotHarness.Acp.Protocol.Optional<T> Optional<T>(
                    JsonElement value, string key, int shape, JsonSerializerOptions options, bool nullable = false)
                {
                    if (!value.TryGetProperty(key, out var field) || !Normalize(ref field, Shapes[shape], required: false, options))
                        return default;

                    return new(Read<T>(field, options, nullable));
                }

                private static bool Normalize(ref JsonElement value, JsonElement schema, bool required, JsonSerializerOptions options)
                {
                    var reading = Matches(value, schema, reading: true);
                    var nullDefault = value.ValueKind == JsonValueKind.Null && Flag(schema, "x-deserialize-default-on-null");
                    if ((!reading && Flag(schema, "x-deserialize-default-on-error")) || nullDefault)
                    {
                        if (schema.TryGetProperty("default", out var fallback))
                            value = fallback;
                        else if (required || nullDefault)
                        {
                            if (schema.TryGetProperty("items", out _))
                                value = EmptyArray;
                            else if (AllowsObject(schema))
                                value = EmptyObject;
                            else
                                return false;
                        }
                        else
                        {
                            return false;
                        }
                    }
                    else if (!reading)
                    {
                        return false;
                    }

                    if (value.ValueKind == JsonValueKind.Array && Flag(schema, "x-deserialize-skip-invalid-items")
                        && schema.TryGetProperty("items", out var items))
                    {
                        var kept = value.EnumerateArray().Where(item => Matches(item, items, reading: true)).ToArray();
                        if (kept.Length != value.GetArrayLength())
                            value = Element(kept, options);
                    }
                    return true;
                }

                private static bool AllowsObject(JsonElement schema) => schema.TryGetProperty("type", out var type)
                    && (type.ValueKind == JsonValueKind.String ? type.GetString() == "object"
                        : type.EnumerateArray().Any(kind => kind.GetString() == "object"));

                internal static Dictionary<string, JsonElement>? Extensions(JsonElement value, ReadOnlySpan<string> known)
                {
                    Dictionary<string, JsonElement>? extensions = null;
                    foreach (var field in value.EnumerateObject())
                    {
                        if (known.Contains(field.Name))
                            continue;
                        extensions ??= new(StringComparer.Ordinal);
                        extensions.Add(field.Name, field.Value.Clone());
                    }
                    return extensions;
                }

                internal static void WriteObject(Utf8JsonWriter writer, Dictionary<string, JsonElement> fields,
                    Dictionary<string, JsonElement>? extensions, ReadOnlySpan<string> known, int shape, JsonSerializerOptions options)
                {
                    if (extensions is not null)
                    {
                        foreach (var (key, value) in extensions)
                        {
                            if (known.Contains(key))
                                throw new JsonException($"Extension data cannot override property '{key}'.");
                            fields.Add(key, value);
                        }
                    }
                    var element = Element(fields, options);
                    Require(element, shape, reading: false);
                    element.WriteTo(writer);
                }

                internal static JsonElement Case<T>(T value, int shape, JsonSerializerOptions options)
                {
                    var element = Element(value, options);
                    Require(element, shape, reading: false);
                    return element;
                }

                internal static JsonElement Without(JsonElement value, ReadOnlySpan<string> keys, JsonSerializerOptions options)
                {
                    if (value.ValueKind != JsonValueKind.Object)
                        return value;

                    var buffer = new System.Buffers.ArrayBufferWriter<byte>();
                    using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = options.MaxDepth }))
                    {
                        writer.WriteStartObject();
                        foreach (var field in value.EnumerateObject())
                        {
                            if (!keys.Contains(field.Name))
                                field.WriteTo(writer);
                        }
                        writer.WriteEndObject();
                    }
                    using var document = JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = options.MaxDepth });
                    return document.RootElement.Clone();
                }

                internal static JsonElement TaggedCase<T>(T value, ReadOnlySpan<(string Key, string JsonLiteral)> tags,
                    int shape, JsonSerializerOptions options)
                {
                    var element = Element(value, options);
                    if (element.ValueKind != JsonValueKind.Object)
                        throw new JsonException("Expected an ACP object.");

                    var buffer = new System.Buffers.ArrayBufferWriter<byte>();
                    using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = options.MaxDepth }))
                    {
                        writer.WriteStartObject();
                        foreach (var (key, literal) in tags)
                        {
                            writer.WritePropertyName(key);
                            writer.WriteRawValue(literal);
                        }
                        foreach (var field in element.EnumerateObject())
                        {
                            foreach (var (key, _) in tags)
                            {
                                if (field.NameEquals(key))
                                    throw new JsonException($"Payload cannot override discriminator property '{key}'.");
                            }
                            field.WriteTo(writer);
                        }
                        writer.WriteEndObject();
                    }
                    using var document = JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = options.MaxDepth });
                    var tagged = document.RootElement.Clone();
                    Require(tagged, shape, reading: false);
                    return tagged;
                }

                internal static void Require(JsonElement value, int shape, bool reading)
                {
                    if (!Matches(value, Shapes[shape], reading))
                        throw new JsonException("The payload does not match its ACP schema.");
                }

                internal static List<int> Select(JsonElement value, ReadOnlySpan<int> alternatives)
                {
                    var candidates = new List<int>();
                    var best = -1;
                    for (var index = 0; index < alternatives.Length; index++)
                    {
                        var schema = Shapes[alternatives[index]];
                        if (!Matches(value, schema, reading: true))
                            continue;
                        var score = Selectors(value, schema);
                        if (score < best)
                            continue;
                        if (score > best)
                        {
                            best = score;
                            candidates.Clear();
                        }
                        candidates.Add(index);
                    }
                    if (candidates.Count == 0)
                        throw new JsonException("No ACP union branch matches the payload.");
                    return candidates;
                }

                private static int Selectors(JsonElement value, JsonElement schema)
                {
                    if (schema.ValueKind != JsonValueKind.Object)
                        return 0;
                    if (schema.TryGetProperty("$ref", out var reference))
                        return Selectors(value, Reference(reference));

                    var score = schema.TryGetProperty("const", out var literal) && JsonElement.DeepEquals(value, literal) ? 1 : 0;
                    if (value.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var properties))
                    {
                        foreach (var field in properties.EnumerateObject())
                        {
                            if (field.Value.ValueKind == JsonValueKind.Object && field.Value.TryGetProperty("const", out var constant)
                                && value.TryGetProperty(field.Name, out var candidate) && JsonElement.DeepEquals(candidate, constant))
                                score++;
                        }
                    }
                    if (schema.TryGetProperty("allOf", out var allOf))
                        score += allOf.EnumerateArray().Sum(clause => Selectors(value, clause));
                    return score;
                }

                private static JsonElement Reference(JsonElement reference) =>
                    Definitions[reference.GetString()!["#/$defs/".Length..]];

                private static bool Matches(JsonElement value, JsonElement schema, bool reading)
                {
                    if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        return schema.GetBoolean();

                    if (schema.TryGetProperty("$ref", out var reference) && !Matches(value, Reference(reference), reading))
                        return false;
                    if (schema.TryGetProperty("type", out var type)
                        && !(type.ValueKind == JsonValueKind.Array
                            ? type.EnumerateArray().Any(kind => HasType(value, kind.GetString()!))
                            : HasType(value, type.GetString()!)))
                        return false;
                    if (schema.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(value, constant))
                        return false;
                    if (schema.TryGetProperty("enum", out var set) && !set.EnumerateArray().Any(item => JsonElement.DeepEquals(value, item)))
                        return false;
                    if (schema.TryGetProperty("allOf", out var all) && !all.EnumerateArray().All(item => Matches(value, item, reading)))
                        return false;
                    if (schema.TryGetProperty("anyOf", out var any) && !any.EnumerateArray().Any(item => Matches(value, item, reading)))
                        return false;
                    if (schema.TryGetProperty("oneOf", out var one) && one.EnumerateArray().Count(item => Matches(value, item, reading)) != 1)
                        return false;
                    if (schema.TryGetProperty("not", out var not) && Matches(value, not, reading: false))
                        return false;
                    if (schema.TryGetProperty("if", out var when) && Matches(value, when, reading: false)
                        && schema.TryGetProperty("then", out var then) && !Matches(value, then, reading))
                        return false;

                    return value.ValueKind switch
                    {
                        JsonValueKind.Object => MatchesObject(value, schema, reading),
                        JsonValueKind.Array => MatchesArray(value, schema, reading),
                        JsonValueKind.String => MatchesString(value, schema),
                        JsonValueKind.Number => MatchesNumber(value, schema),
                        _ => true
                    };
                }

                private static bool MatchesObject(JsonElement value, JsonElement schema, bool reading)
                {
                    if (schema.TryGetProperty("required", out var required)
                        && !required.EnumerateArray().All(key => value.TryGetProperty(key.GetString()!, out _)))
                        return false;

                    schema.TryGetProperty("properties", out var properties);
                    var hasAdditional = schema.TryGetProperty("additionalProperties", out var additional);
                    var hasPropertyNames = schema.TryGetProperty("propertyNames", out var propertyNames);
                    foreach (var field in value.EnumerateObject())
                    {
                        if (hasPropertyNames && !Matches(Element(field.Name, AcpJsonContext.Default.Options), propertyNames, reading: false))
                            return false;
                        if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty(field.Name, out var property))
                        {
                            if (!Matches(field.Value, property, reading)
                                && !(reading && (Flag(property, "x-deserialize-default-on-error")
                                    || field.Value.ValueKind == JsonValueKind.Null && Flag(property, "x-deserialize-default-on-null"))))
                                return false;
                        }
                        else if (hasAdditional && !Matches(field.Value, additional, reading))
                        {
                            return false;
                        }
                    }
                    return true;
                }

                private static bool MatchesArray(JsonElement value, JsonElement schema, bool reading)
                {
                    if (schema.TryGetProperty("minItems", out var min) && value.GetArrayLength() < min.GetInt32())
                        return false;
                    return !schema.TryGetProperty("items", out var items)
                        || reading && Flag(schema, "x-deserialize-skip-invalid-items")
                        || value.EnumerateArray().All(item => Matches(item, items, reading));
                }

                private static bool MatchesString(JsonElement value, JsonElement schema)
                {
                    if (!schema.TryGetProperty("minLength", out var min) && !schema.TryGetProperty("maxLength", out _))
                        return true;
                    var count = 0;
                    foreach (var _ in value.GetString()!.EnumerateRunes())
                        count++;
                    return (min.ValueKind == JsonValueKind.Undefined || count >= min.GetInt32())
                        && (!schema.TryGetProperty("maxLength", out var max) || count <= max.GetInt32());
                }

                private static bool MatchesNumber(JsonElement value, JsonElement schema)
                {
                    if (schema.TryGetProperty("format", out var format) && !(format.GetString() switch
                    {
                        "int32" => value.TryGetInt32(out _),
                        "int64" => value.TryGetInt64(out _),
                        "uint16" => value.TryGetUInt16(out _),
                        "uint32" => value.TryGetUInt32(out _),
                        "uint64" => value.TryGetUInt64(out _),
                        "double" => value.TryGetDouble(out var number) && double.IsFinite(number),
                        _ => true
                    }))
                        return false;

                    if (schema.TryGetProperty("minimum", out var min) && CompareNumber(value, min) < 0)
                        return false;
                    if (schema.TryGetProperty("maximum", out var max) && CompareNumber(value, max) > 0)
                        return false;
                    return true;
                }

                private static int CompareNumber(JsonElement left, JsonElement right) =>
                    left.TryGetDecimal(out var a) && right.TryGetDecimal(out var b)
                        ? a.CompareTo(b)
                        : left.GetDouble().CompareTo(right.GetDouble());

                private static bool HasType(JsonElement value, string type) => type switch
                {
                    "object" => value.ValueKind == JsonValueKind.Object,
                    "array" => value.ValueKind == JsonValueKind.Array,
                    "string" => value.ValueKind == JsonValueKind.String,
                    "number" => value.ValueKind == JsonValueKind.Number,
                    "integer" => value.ValueKind == JsonValueKind.Number && (value.TryGetInt64(out _) || value.TryGetUInt64(out _)),
                    "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "null" => value.ValueKind == JsonValueKind.Null,
                    _ => throw new JsonException($"Unsupported schema type '{type}'.")
                };

                private static bool Flag(JsonElement schema, string key) => schema.ValueKind == JsonValueKind.Object
                    && schema.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
            }
            """;
    }
}
