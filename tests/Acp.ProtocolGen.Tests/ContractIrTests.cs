using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Acp.ProtocolGen.Tests;

public sealed class ContractIrTests
{
    private const string DefinitionPrefix = "#/$defs/";
    private static string UpstreamDirectory => Path.Combine(AppContext.BaseDirectory, "upstream");

    [Theory]
    [InlineData("v1-base", 1, 25)]
    [InlineData("v1-extended", 1, 41)]
    [InlineData("v2-base", 2, 18)]
    [InlineData("v2-extended", 2, 34)]
    public void ResolvesAllPinnedTypesAndTypedMethodOperations(string profileId, int version, int operationCount)
    {
        var (schemaPath, metadataPath) = ProfilePaths(profileId);
        var ir = ContractIrReader.Read(schemaPath, metadataPath);
        using var schema = ReadJson(schemaPath);
        using var metadata = ReadJson(metadataPath);
        var definitions = schema.RootElement.GetProperty("$defs").EnumerateObject().ToArray();

        Assert.Equal(version, ir.ProtocolVersion);
        var expectedKeys = definitions.Select(definition => definition.Name).Order(StringComparer.Ordinal);
        Assert.Equal(expectedKeys, ir.Types.Keys.Order(StringComparer.Ordinal));
        foreach (var definition in definitions)
        {
            var type = ir.Types[definition.Name];
            Assert.Equal(definition.Name, type.Name);
            Assert.True(JsonElement.DeepEquals(definition.Value, type.Schema),
                $"IR did not retain the original schema for '{definition.Name}'.");

            var expectedReferences = DefinitionReferences(definition.Value).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal);
            var actualReferences = type.References.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            Assert.Equal(expectedReferences, actualReferences);
        }

        Assert.Equal(operationCount, ir.Methods.Count);
        var expectedMethods = ReadMetadataMethods(metadata.RootElement)
            .OrderBy(method => method.Lane, StringComparer.Ordinal)
            .ThenBy(method => method.Name, StringComparer.Ordinal)
            .ToArray();
        var actualMethods = ir.Methods.Select(method => (method.Lane, method.Name))
            .Distinct()
            .OrderBy(method => method.Lane, StringComparer.Ordinal)
            .ThenBy(method => method.Name, StringComparer.Ordinal);
        Assert.Equal(expectedMethods, actualMethods);

        var expectedPayloads = definitions
            .Where(definition => definition.Value.TryGetProperty("x-method", out _))
            .Select(definition => (
                Lane: definition.Value.GetProperty("x-side").GetString()!,
                Name: definition.Value.GetProperty("x-method").GetString()!,
                Type: definition.Name));
        Assert.Equal(OrderPayloads(expectedPayloads), OrderPayloads(ir.Methods.SelectMany(TypedPayloads)));
    }

    [Theory]
    [InlineData("v1-base", 1, false)]
    [InlineData("v1-extended", 1, true)]
    [InlineData("v2-base", 2, false)]
    [InlineData("v2-extended", 2, true)]
    public void ResolvesWireKindsAndPreservesVersionSpecificIdSemantics(string profileId, int version, bool extended)
    {
        var (schemaPath, metadataPath) = ProfilePaths(profileId);
        var ir = ContractIrReader.Read(schemaPath, metadataPath);

        AssertMethod(ir, "agent", "session/prompt", "PromptRequest", "PromptResponse");
        AssertMethod(ir, "agent", "session/cancel", version == 1 ? "CancelNotification" : "CancelSessionNotification");
        AssertMethod(ir, "client", "session/update", version == 1 ? "SessionNotification" : "UpdateSessionNotification");
        AssertMethod(ir, "protocol", "$/cancel_request", "CancelRequestNotification");

        if (extended)
        {
            AssertMethod(ir, "agent", "mcp/message", "MessageMcpNotification");
            AssertMethod(ir, "client", "mcp/message", "MessageMcpRequest", "MessageMcpResponse");
            AssertMethod(ir, "proxy", "proxy/initialize", "InitializeProxyRequest", "InitializeProxyResponse");
            AssertMethod(ir, "proxy", "proxy/successor", "ProxySuccessorRequest", "ProxySuccessorResponse");
            AssertMethod(ir, "proxy", "proxy/successor", "ProxySuccessorNotification");
        }

        var requestId = ir.Types["RequestId"].Schema;
        string[] requestKinds = version == 1 ? ["integer", "null", "string"] : ["integer", "string"];
        Assert.Equal(requestKinds, IdKinds(requestId));
        var integerId = Assert.Single(requestId.GetProperty("anyOf").EnumerateArray(),
            choice => choice.GetProperty("type").GetString() == "integer");
        Assert.Equal("int64", integerId.GetProperty("format").GetString());

        var clientRequestId = ir.Types["ClientRequest"].Schema.GetProperty("properties").GetProperty("id");
        Assert.Equal(["RequestId"], DefinitionReferences(clientRequestId));
        var agentReplies = ir.Types["AgentResponse"].Schema.GetProperty("anyOf").EnumerateArray();
        var success = Assert.Single(agentReplies, reply => reply.GetProperty("properties").TryGetProperty("result", out _));
        var error = Assert.Single(agentReplies, reply => reply.GetProperty("properties").TryGetProperty("error", out _));
        Assert.Equal(["RequestId"], DefinitionReferences(success.GetProperty("properties").GetProperty("id")));

        var errorId = error.GetProperty("properties").GetProperty("id");
        if (version == 1)
        {
            Assert.Equal(["RequestId"], DefinitionReferences(errorId));
        }
        else
        {
            Assert.Equal(["integer", "null", "string"], IdKinds(errorId));
            AssertMethod(ir, "agent", "tool_call/cancel", "CancelToolCallRequest", "CancelToolCallResponse");
            AssertMethod(ir, "agent", "terminal/cancel", "CancelTerminalRequest", "CancelTerminalResponse");
        }
    }

    [Theory]
    [InlineData("missing definition")]
    [InlineData("missing typed method")]
    [InlineData("missing response from envelope")]
    public void RejectsBrokenReferencesAndMethodBindings(string damage)
    {
        var (schemaPath, metadataPath) = ProfilePaths("v1-base");
        var schema = JsonNode.Parse(File.ReadAllText(schemaPath))!;
        var definitions = schema["$defs"]!.AsObject();

        switch (damage)
        {
            case "missing definition":
                definitions["PromptRequest"]!["properties"]!["prompt"] = new JsonObject
                {
                    ["$ref"] = DefinitionPrefix + "UnresolvedFixture"
                };
                break;
            case "missing typed method":
                definitions["PromptRequest"]!.AsObject().Remove("x-method");
                break;
            case "missing response from envelope":
                var results = definitions["AgentResponse"]!["anyOf"]![0]!["properties"]!["result"]!["anyOf"]!.AsArray();
                var response = Assert.Single(results, choice =>
                    choice!["allOf"]![0]!["$ref"]!.GetValue<string>() == DefinitionPrefix + "PromptResponse");
                results.Remove(response);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(damage), damage, null);
        }

        var directory = Directory.CreateTempSubdirectory("acp-contract-ir-");
        try
        {
            var fixture = Path.Combine(directory.FullName, "schema.json");
            File.WriteAllText(fixture, schema.ToJsonString());

            var error = Record.Exception(() => ContractIrReader.Read(fixture, metadataPath));
            Assert.True(error is InvalidDataException or JsonException,
                $"Expected an input error for {damage}, received {error?.GetType().Name ?? "no error"}.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static (string Schema, string Metadata) ProfilePaths(string profileId)
    {
        using var manifest = ReadJson(Path.Combine(UpstreamDirectory, "schema.lock.json"));
        var profile = Assert.Single(manifest.RootElement.GetProperty("profiles").EnumerateArray(),
            profile => profile.GetProperty("id").GetString() == profileId);

        string Asset(string key) =>
            Path.Combine(UpstreamDirectory, profile.GetProperty(key).GetProperty("path").GetString()!);

        return (Asset("schema"), Asset("meta"));
    }

    private static JsonDocument ReadJson(string path) => JsonDocument.Parse(File.ReadAllBytes(path));

    private static IEnumerable<(string Lane, string Name)> ReadMetadataMethods(JsonElement metadata)
    {
        foreach (var lane in new[] { "agent", "client", "protocol", "proxy" })
        {
            if (metadata.TryGetProperty(lane + "Methods", out var methods))
                foreach (var method in methods.EnumerateObject())
                    yield return (lane, method.Value.GetString()!);
        }
    }

    private static IEnumerable<string> DefinitionReferences(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in node.EnumerateObject())
            {
                if (property.NameEquals("$ref"))
                {
                    var reference = property.Value.GetString()!;
                    Assert.StartsWith(DefinitionPrefix, reference);
                    yield return reference[DefinitionPrefix.Length..];
                }
                else
                {
                    foreach (var reference in DefinitionReferences(property.Value))
                        yield return reference;
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                foreach (var reference in DefinitionReferences(item))
                    yield return reference;
        }
    }

    private static IEnumerable<(string Lane, string Name, string Type)> TypedPayloads(MethodIr method)
    {
        yield return (method.Lane, method.Name, method.ParameterType);
        if (method.ResultType is { } result)
            yield return (method.Lane, method.Name, result);
    }

    private static IEnumerable<(string Lane, string Name, string Type)> OrderPayloads(
        IEnumerable<(string Lane, string Name, string Type)> payloads) =>
        payloads.OrderBy(payload => payload.Lane, StringComparer.Ordinal)
            .ThenBy(payload => payload.Name, StringComparer.Ordinal)
            .ThenBy(payload => payload.Type, StringComparer.Ordinal);

    private static IEnumerable<string?> IdKinds(JsonElement schema) =>
        schema.GetProperty("anyOf").EnumerateArray()
            .Select(choice => choice.GetProperty("type").GetString())
            .Order(StringComparer.Ordinal);

    private static void AssertMethod(ContractIr ir, string lane, string name, string parameterType, string? resultType = null)
    {
        var method = Assert.Single(ir.Methods, candidate =>
            candidate.Lane == lane && candidate.Name == name && (candidate.ResultType is null) == (resultType is null));
        Assert.Equal(parameterType, method.ParameterType);
        Assert.Equal(resultType, method.ResultType);
    }
}
