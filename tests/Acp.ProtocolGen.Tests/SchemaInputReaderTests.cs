using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Acp.ProtocolGen.Tests;

public sealed class SchemaInputReaderTests
{
    private static string UpstreamDirectory => Path.Combine(AppContext.BaseDirectory, "upstream");

    private static readonly (string Property, string Lane)[] Lanes =
    [
        ("agentMethods", "agent"),
        ("clientMethods", "client"),
        ("protocolMethods", "protocol"),
        ("proxyMethods", "proxy")
    ];

    [Theory]
    [InlineData("v1-base")]
    [InlineData("v1-extended")]
    [InlineData("v2-base")]
    [InlineData("v2-extended")]
    public void ReadsVerifiedProfilesWithoutLosingDefinitionsOrMethodDirections(string profileId)
    {
        using var document = OpenLock();
        var profile = Assert.Single(document.RootElement.GetProperty("profiles").EnumerateArray(),
            item => item.GetProperty("id").GetString() == profileId);
        Assert.Matches("^[0-9a-f]{40}$", profile.GetProperty("upstreamCommit").GetString()!);

        var schemaPath = VerifyAsset(profile.GetProperty("schema"));
        var metadataPath = VerifyAsset(profile.GetProperty("meta"));
        var input = SchemaInputReader.Read(schemaPath, metadataPath);

        using var schema = JsonDocument.Parse(File.ReadAllBytes(schemaPath));
        using var metadata = JsonDocument.Parse(File.ReadAllBytes(metadataPath));
        var expectedDefinitions = schema.RootElement.GetProperty("$defs").EnumerateObject()
            .Select(definition => definition.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var expectedMethods = EnumerateMethods(metadata.RootElement)
            .OrderBy(method => method.Lane, StringComparer.Ordinal)
            .ThenBy(method => method.Name, StringComparer.Ordinal)
            .ToArray();
        var actualMethods = input.Methods.Select(method => (method.Lane, method.Name)).ToArray();

        Assert.Equal(metadata.RootElement.GetProperty("version").GetInt32(), input.ProtocolVersion);
        Assert.Equal(expectedDefinitions, input.Definitions);
        Assert.Equal(expectedMethods, actualMethods);
    }

    private const string MinimalSchema = """{"$defs":{"Model":{"type":"object"}}}""";

    [Theory]
    [InlineData("unsupported version", MinimalSchema,
        """{"version":99,"agentMethods":{"new":"session/new"},"clientMethods":{"update":"session/update"},"protocolMethods":{"cancel":"$/cancel_request"}}""")]
    [InlineData("duplicate method in one lane", MinimalSchema,
        """{"version":1,"agentMethods":{"new1":"session/new","new2":"session/new"},"clientMethods":{"update":"session/update"},"protocolMethods":{"cancel":"$/cancel_request"}}""")]
    [InlineData("missing client method section", MinimalSchema,
        """{"version":1,"agentMethods":{"new":"session/new"},"protocolMethods":{"cancel":"$/cancel_request"}}""")]
    [InlineData("missing schema definitions", "{}",
        """{"version":1,"agentMethods":{"new":"session/new"},"clientMethods":{"update":"session/update"},"protocolMethods":{"cancel":"$/cancel_request"}}""")]
    public void RejectsMalformedInputs(string scenario, string schema, string metadata)
    {
        var temporary = Directory.CreateTempSubdirectory("acp-protocolgen-");
        try
        {
            var schemaPath = Path.Combine(temporary.FullName, "schema.json");
            var metadataPath = Path.Combine(temporary.FullName, "meta.json");
            File.WriteAllText(schemaPath, schema);
            File.WriteAllText(metadataPath, metadata);

            var error = Record.Exception(() => SchemaInputReader.Read(schemaPath, metadataPath));

            Assert.True(error is InvalidDataException or JsonException,
                $"Expected an input error for {scenario}, received {error?.GetType().Name ?? "no error"}.");
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static JsonDocument OpenLock() =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(UpstreamDirectory, "schema.lock.json")));

    private static string VerifyAsset(JsonElement asset)
    {
        var relativePath = asset.GetProperty("path").GetString()!;
        Assert.False(Path.IsPathRooted(relativePath));
        var path = Path.Combine(UpstreamDirectory, relativePath);
        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

        Assert.Equal(digest, asset.GetProperty("sha256").GetString());
        return path;
    }

    private static IEnumerable<(string Lane, string Name)> EnumerateMethods(JsonElement metadata)
    {
        foreach (var (property, lane) in Lanes)
        {
            if (lane == "proxy" && !metadata.TryGetProperty(property, out _))
                continue;

            foreach (var method in metadata.GetProperty(property).EnumerateObject())
                yield return (lane, method.Value.GetString()!);
        }
    }
}
