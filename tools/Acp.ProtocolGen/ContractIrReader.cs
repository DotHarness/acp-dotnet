using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Acp.ProtocolGen;

public static class ContractIrReader
{
    private static readonly string[] CompositionKeywords = ["allOf", "anyOf", "oneOf"];

    public static ContractIr Read(string schemaPath, string metadataPath)
    {
        var input = SchemaInputReader.Read(schemaPath, metadataPath);
        using var stream = File.OpenRead(schemaPath);
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        var definitions = root.GetProperty("$defs");
        var index = new SchemaIndex(root);
        var references = index.ReadDefinitionReferences();
        var types = new SortedDictionary<string, TypeIr>(StringComparer.Ordinal);

        foreach (var definition in definitions.EnumerateObject())
        {
            types.Add(definition.Name, new TypeIr(
                definition.Name, definition.Value.Clone(),
                references.TryGetValue(definition.Name, out var targets) ? targets.ToArray() : []));
        }

        var methods = ReadMethods(root, definitions, input.Methods, index);
        if (root.TryGetProperty("x-methods", out var methodTable))
            ValidateMethodTable(methodTable, methods, index);

        return new ContractIr(input.ProtocolVersion, new ReadOnlyDictionary<string, TypeIr>(types), methods);
    }

    private static MethodIr[] ReadMethods(
        JsonElement root, JsonElement definitions, IReadOnlyList<InputMethod> methods, SchemaIndex index)
    {
        var metadata = methods.ToHashSet();
        var annotations = ReadAnnotations(definitions);
        var payloads = new Dictionary<(InputMethod Method, PayloadKind Kind), string>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        // Request and notification envelopes are named by sender. Responses are named by responder.
        AddNamed("agent", "ClientRequest", PayloadKind.Request);
        AddNamed("agent", "ClientNotification", PayloadKind.Notification);
        AddNamed("agent", "AgentResponse", PayloadKind.Result);
        AddNamed("client", "AgentRequest", PayloadKind.Request);
        AddNamed("client", "AgentNotification", PayloadKind.Notification);
        AddNamed("client", "ClientResponse", PayloadKind.Result);
        AddNamed("proxy", "ProxyRequest", PayloadKind.Request);
        AddNamed("proxy", "ProxyNotification", PayloadKind.Notification);
        AddNamed("proxy", "ProxyResponse", PayloadKind.Result);

        // Protocol control messages have their own inline envelope, not a named sender envelope.
        if (root.TryGetProperty("anyOf", out var alternatives))
        {
            var protocol = alternatives.EnumerateArray()
                .Where(schema => schema.ValueKind == JsonValueKind.Object
                    && schema.TryGetProperty("title", out var title)
                    && title.ValueKind == JsonValueKind.String && title.GetString() == "ProtocolLevel")
                .ToArray();
            if (protocol.Length > 1)
                throw new InvalidDataException("The protocol has multiple ProtocolLevel envelopes.");
            if (protocol.Length == 1)
                AddPayloads("protocol", protocol[0], PayloadKind.Notification);
        }

        var result = new List<MethodIr>();
        foreach (var method in methods)
        {
            var hasRequest = payloads.TryGetValue((method, PayloadKind.Request), out var request);
            var hasResult = payloads.TryGetValue((method, PayloadKind.Result), out var response);
            var hasNotification = payloads.TryGetValue((method, PayloadKind.Notification), out var notification);

            if (hasRequest != hasResult || (!hasRequest && !hasNotification))
                throw new InvalidDataException($"Incomplete envelope mapping for '{method.Lane}:{method.Name}'.");

            // Extended proxy/successor is both a request and a notification under one metadata entry.
            if (hasRequest)
                result.Add(new MethodIr(method.Lane, method.Name, request!, response));
            if (hasNotification)
                result.Add(new MethodIr(method.Lane, method.Name, notification!, null));
        }

        var orphan = annotations.Keys.Where(name => !used.Contains(name)).Order(StringComparer.Ordinal).FirstOrDefault();
        if (orphan is not null)
            throw new InvalidDataException($"Method payload '{orphan}' is not present in a protocol envelope.");

        return result.ToArray();

        void AddNamed(string lane, string name, PayloadKind kind)
        {
            if (definitions.TryGetProperty(name, out var envelope))
                AddPayloads(lane, envelope, kind);
        }

        void AddPayloads(string lane, JsonElement envelope, PayloadKind kind)
        {
            var field = kind == PayloadKind.Result ? "result" : "params";
            foreach (var type in ReadEnvelopePayloads(envelope, field, index))
            {
                if (!annotations.TryGetValue(type, out var method))
                {
                    if (type == ExtensionPayload(kind))
                        continue;

                    throw new InvalidDataException($"Envelope payload '{type}' has no method annotations.");
                }

                if (method.Lane != lane || !metadata.Contains(method))
                    throw new InvalidDataException($"Envelope payload '{type}' disagrees with metadata for '{lane}'.");

                if (!payloads.TryAdd((method, kind), type))
                    throw new InvalidDataException($"Multiple {kind} payloads for '{lane}:{method.Name}'.");

                used.Add(type);
            }
        }
    }

    private static string ExtensionPayload(PayloadKind kind) => kind switch
    {
        PayloadKind.Request => "ExtRequest",
        PayloadKind.Notification => "ExtNotification",
        _ => "ExtResponse"
    };

    private static Dictionary<string, InputMethod> ReadAnnotations(JsonElement definitions)
    {
        var annotations = new Dictionary<string, InputMethod>(StringComparer.Ordinal);
        foreach (var definition in definitions.EnumerateObject())
        {
            if (definition.Value.ValueKind != JsonValueKind.Object)
                continue;

            var hasLane = definition.Value.TryGetProperty("x-side", out var lane);
            var hasMethod = definition.Value.TryGetProperty("x-method", out var method);
            if (!hasLane && !hasMethod)
                continue;

            if (!hasLane || !hasMethod || lane.ValueKind != JsonValueKind.String
                || method.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(lane.GetString())
                || string.IsNullOrWhiteSpace(method.GetString()))
            {
                throw new InvalidDataException($"Invalid method annotations on '{definition.Name}'.");
            }

            annotations.Add(definition.Name, new InputMethod(lane.GetString()!, method.GetString()!));
        }

        return annotations;
    }

    private static IEnumerable<string> ReadEnvelopePayloads(JsonElement envelope, string field, SchemaIndex index)
    {
        var pending = new Stack<JsonElement>();
        var seen = new HashSet<JsonElement>();
        var names = new SortedSet<string>(StringComparer.Ordinal);
        pending.Push(envelope);

        while (pending.TryPop(out var schema))
        {
            if (!seen.Add(schema) || schema.ValueKind != JsonValueKind.Object)
                continue;

            if (schema.TryGetProperty("$ref", out var reference))
                pending.Push(index.Resolve(ReadReference(reference)).Schema);

            if (schema.TryGetProperty("properties", out var properties) && properties.TryGetProperty(field, out var payload))
                AppendPayloadAlternatives(payload, names, index);

            foreach (var keyword in CompositionKeywords)
            {
                if (!schema.TryGetProperty(keyword, out var composed))
                    continue;
                foreach (var alternative in composed.EnumerateArray())
                    pending.Push(alternative);
            }
        }

        return names;
    }

    private static void AppendPayloadAlternatives(JsonElement payload, SortedSet<string> names, SchemaIndex index)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Envelope payload alternatives must be named schemas or null.");

        if (payload.TryGetProperty("$ref", out var reference))
        {
            names.Add(index.ResolveDefinition(ReadReference(reference)));
            return;
        }

        if (payload.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            && type.GetString() == "null")
        {
            return;
        }

        var hasAlternatives = false;
        foreach (var keyword in CompositionKeywords)
        {
            if (!payload.TryGetProperty(keyword, out var composed))
                continue;

            hasAlternatives = true;
            foreach (var alternative in composed.EnumerateArray())
                AppendPayloadAlternatives(alternative, names, index);
        }

        if (!hasAlternatives)
            throw new InvalidDataException("Envelope payload alternatives must be named schemas or null.");
    }

    private static void ValidateMethodTable(JsonElement table, MethodIr[] methods, SchemaIndex index)
    {
        var expected = new Dictionary<(string Lane, string Method, string Field), string>();
        foreach (var method in methods)
        {
            if (method.ResultType is { } result)
            {
                expected.Add((method.Lane, method.Name, "request"), method.ParameterType);
                expected.Add((method.Lane, method.Name, "result"), result);
            }
            else
            {
                expected.Add((method.Lane, method.Name, "notification"), method.ParameterType);
            }
        }

        foreach (var lane in RequireObject(table, "x-methods").EnumerateObject())
        foreach (var method in RequireObject(lane.Value, $"x-methods/{lane.Name}").EnumerateObject())
        foreach (var field in RequireObject(method.Value, $"x-methods/{lane.Name}/{method.Name}").EnumerateObject())
        {
            if (!expected.Remove((lane.Name, method.Name, field.Name), out var type)
                || index.ResolveDefinition(ReadReference(field.Value)) != type)
            {
                throw new InvalidDataException(
                    $"'x-methods/{lane.Name}/{method.Name}/{field.Name}' disagrees with the envelope mapping.");
            }
        }

        if (expected.Keys.FirstOrDefault() is { Lane: not null } missing)
            throw new InvalidDataException($"'x-methods/{missing.Lane}/{missing.Method}/{missing.Field}' is missing.");
    }

    private static JsonElement RequireObject(JsonElement element, string path) =>
        element.ValueKind == JsonValueKind.Object
            ? element
            : throw new InvalidDataException($"'{path}' must be a JSON object.");

    private static string ReadReference(JsonElement element) =>
        element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } reference
            ? reference
            : throw new InvalidDataException("A schema reference must be a nonempty string.");

    private enum PayloadKind { Request, Notification, Result }

    private sealed class SchemaIndex
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        private readonly Dictionary<string, SchemaTarget> _pointers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SchemaTarget> _anchors = new(StringComparer.Ordinal);

        public SchemaIndex(JsonElement root) => Index(root, "", null, isDefinition: false);

        public Dictionary<string, SortedSet<string>> ReadDefinitionReferences()
        {
            var result = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            foreach (var (pointer, source) in _pointers)
            {
                if (source.Schema.ValueKind != JsonValueKind.Object
                    || !source.Schema.TryGetProperty("$ref", out var element))
                {
                    continue;
                }

                var reference = ReadReference(element);
                var target = Resolve(reference);
                if (source.Owner is not { } name)
                    continue;
                if (target.Owner is not { } owner)
                    throw new InvalidDataException($"'{pointer}' refers outside named definitions: '{reference}'.");

                if (!result.TryGetValue(name, out var refs))
                {
                    refs = new SortedSet<string>(StringComparer.Ordinal);
                    result.Add(name, refs);
                }

                refs.Add(owner);
            }

            return result;
        }

        public string ResolveDefinition(string reference)
        {
            var target = Resolve(reference);
            return target.IsDefinition && target.Owner is { } name
                ? name
                : throw new InvalidDataException($"Envelope reference '{reference}' is not a named definition.");
        }

        public SchemaTarget Resolve(string reference)
        {
            if (!reference.StartsWith('#'))
                throw new InvalidDataException($"External schema reference '{reference}' is not supported.");

            var fragment = DecodeFragment(reference);
            if (fragment.Length == 0 || fragment.StartsWith('/'))
            {
                for (var i = 0; i < fragment.Length; i++)
                {
                    if (fragment[i] == '~' && (i + 1 == fragment.Length || fragment[++i] is not ('0' or '1')))
                        throw new InvalidDataException($"Invalid JSON pointer escape in '{reference}'.");
                }

                if (_pointers.TryGetValue(fragment, out var target))
                    return target;
            }
            else if (_anchors.TryGetValue(fragment, out var target))
            {
                return target;
            }

            throw new InvalidDataException($"Unresolved schema reference '{reference}'.");
        }

        private void Index(JsonElement schema, string path, string? owner, bool isDefinition)
        {
            if (schema.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException($"'{path}' must be an object or boolean schema.");

            var target = new SchemaTarget(schema, owner, isDefinition);
            _pointers.Add(path, target);
            if (schema.ValueKind != JsonValueKind.Object)
                return;

            foreach (var property in schema.EnumerateObject())
            {
                var value = property.Value;
                var childPath = path + "/" + EscapeToken(property.Name);
                switch (property.Name)
                {
                    case "$anchor":
                        var anchor = ReadReference(value);
                        if (!IsAnchor(anchor) || !_anchors.TryAdd(anchor, target))
                            throw new InvalidDataException($"Invalid or duplicate schema anchor '{anchor}'.");
                        break;
                    case "$id" when path.Length != 0:
                    case "$dynamicRef":
                    case "$dynamicAnchor":
                        throw new InvalidDataException($"Unsupported schema reference keyword at '{childPath}'.");
                    case "$defs":
                    case "properties":
                    case "patternProperties":
                    case "dependentSchemas":
                        foreach (var entry in RequireObject(value, childPath).EnumerateObject())
                        {
                            var topLevelDefinition = path.Length == 0 && property.Name == "$defs";
                            Index(entry.Value, childPath + "/" + EscapeToken(entry.Name),
                                topLevelDefinition ? entry.Name : owner, topLevelDefinition);
                        }
                        break;
                    case "allOf":
                    case "anyOf":
                    case "oneOf":
                    case "prefixItems":
                        if (value.ValueKind != JsonValueKind.Array)
                            throw new InvalidDataException($"'{childPath}' must be an array of schemas.");
                        var i = 0;
                        foreach (var item in value.EnumerateArray())
                            Index(item, childPath + "/" + (i++).ToString(CultureInfo.InvariantCulture), owner, false);
                        break;
                    case "items":
                    case "additionalProperties":
                    case "unevaluatedProperties":
                    case "unevaluatedItems":
                    case "propertyNames":
                    case "contains":
                    case "contentSchema":
                    case "not":
                    case "if":
                    case "then":
                    case "else":
                        Index(value, childPath, owner, false);
                        break;
                }
            }
        }

        private static string EscapeToken(string token) => token.Replace("~", "~0").Replace("/", "~1");

        private static bool IsAnchor(string name) =>
            name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_')
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

        private static string DecodeFragment(string reference)
        {
            var fragment = reference.AsSpan(1);
            if (!fragment.Contains('%'))
                return fragment.ToString();

            var decoded = new StringBuilder(fragment.Length);
            for (var i = 0; i < fragment.Length;)
            {
                if (fragment[i] != '%')
                {
                    decoded.Append(fragment[i++]);
                    continue;
                }

                var bytes = new List<byte>();
                while (i < fragment.Length && fragment[i] == '%')
                {
                    if (i + 2 >= fragment.Length
                        || !byte.TryParse(fragment.Slice(i + 1, 2), NumberStyles.AllowHexSpecifier,
                            CultureInfo.InvariantCulture, out var value))
                    {
                        throw new InvalidDataException($"Invalid URI escape in schema reference '{reference}'.");
                    }

                    bytes.Add(value);
                    i += 3;
                }

                try
                {
                    decoded.Append(StrictUtf8.GetString(bytes.ToArray()));
                }
                catch (DecoderFallbackException error)
                {
                    throw new InvalidDataException($"Invalid UTF-8 URI escape in schema reference '{reference}'.", error);
                }
            }

            return decoded.ToString();
        }
    }

    private readonly record struct SchemaTarget(JsonElement Schema, string? Owner, bool IsDefinition);
}
