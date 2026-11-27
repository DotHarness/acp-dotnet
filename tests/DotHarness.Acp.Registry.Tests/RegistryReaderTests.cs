using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace DotHarness.Acp.Registry.Tests;

public class RegistryReaderTests
{
    internal const string Agent = """
        {
            "id": "example-agent",
            "name": "Example Agent",
            "description": "Protocol example",
            "version": "1.2.0",
            "license_url": "https://example.test/license",
            "website": "https://example.test",
            "repository": "https://example.test/source",
            "authors": ["Example"],
            "license": "Apache-2.0",
            "icon": "https://example.test/icon.svg",
            "distribution": {
                "binary": {
                    "linux-x86_64": {
                        "archive": "https://example.test/agent.tar.gz",
                        "cmd": "./example-agent",
                        "sha256": "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
                        "args": ["stdio"],
                        "env": { "EXAMPLE_SETTING": "binary" }
                    }
                },
                "npx": {"package": "@example/agent@1.2.0", "args": ["serve"], "env": {"EXAMPLE_SETTING": "npx"}},
                "uvx": {"package": "example-agent==1.2.0", "args": ["--acp"]}
            },
            "future": {"values": [1, true, null]}
        }
        """;

    [Fact]
    public async Task ReadsAllThreeDistributionsAndPreservesUnknownAgentMetadata()
    {
        var agent = await ReadAgentAsync(Agent);
        var release = Assert.IsType<RegistryRelease>(agent.SelectRelease(RegistryReleaseChannel.Stable));
        Assert.Equal("1.2.0", release.Version);
        Assert.Equal(new Uri("https://example.test/license"), agent.LicenseUrl);
        Assert.Equal(new Uri("https://example.test/source"), agent.Repository);
        Assert.Equal(new Uri("https://example.test"), agent.Website);
        Assert.Equal("Example", Assert.Single(agent.Authors));

        var target = Assert.IsType<RegistryBinaryTarget>(release.Distribution.FindBinary(RegistryPlatform.LinuxX64));
        Assert.Equal(new Uri("https://example.test/agent.tar.gz"), target.Archive);
        Assert.Equal("./example-agent", target.Command);
        Assert.Equal(64, target.Sha256!.Length);
        Assert.Equal("stdio", Assert.Single(target.Arguments));
        Assert.Equal("binary", target.Environment["EXAMPLE_SETTING"]);
        Assert.Null(release.Distribution.FindBinary(RegistryPlatform.LinuxX64Musl));
        Assert.Null(release.Distribution.FindBinary(RegistryPlatform.WindowsX64));
        Assert.Equal("@example/agent@1.2.0", release.Distribution.Npx!.Package);
        Assert.Equal("npx", release.Distribution.Npx.Environment["EXAMPLE_SETTING"]);
        Assert.Equal("example-agent==1.2.0", release.Distribution.Uvx!.Package);
        Assert.Empty(release.Distribution.Uvx.Environment);
        Assert.Equal(JsonValueKind.Null, agent.Metadata["future"].GetProperty("values")[2].ValueKind);
    }

    [Theory]
    [InlineData("darwin-aarch64", RegistryPlatform.MacOSArm64)]
    [InlineData("darwin-x86_64", RegistryPlatform.MacOSX64)]
    [InlineData("linux-aarch64", RegistryPlatform.LinuxArm64)]
    [InlineData("linux-aarch64-musl", RegistryPlatform.LinuxArm64Musl)]
    [InlineData("linux-x86_64", RegistryPlatform.LinuxX64)]
    [InlineData("linux-x86_64-musl", RegistryPlatform.LinuxX64Musl)]
    [InlineData("windows-aarch64", RegistryPlatform.WindowsArm64)]
    [InlineData("windows-x86_64", RegistryPlatform.WindowsX64)]
    public async Task ResolvesEachDocumentedPlatformKeyExactly(string wireKey, RegistryPlatform platform)
    {
        var agent = await ReadAgentAsync(Agent.Replace("linux-x86_64", wireKey, StringComparison.Ordinal));
        var pair = Assert.Single(agent.Release.Distribution.BinaryTargets);
        Assert.Equal(platform, pair.Key);
        Assert.Same(pair.Value, agent.Release.Distribution.FindBinary(platform));
    }

    [Theory]
    [InlineData("1.2.0", "1.3.0-preview.12", true)]
    [InlineData("1.2.0", "1.3.0", true)]
    [InlineData("1.2.0", "1.2.0-preview.999", false)]
    [InlineData("1.2.0", "1.2.0", false)]
    [InlineData("1.10.0", "1.9.0-preview.99", false)]
    [InlineData("1.9999999999999999999.0", "1.10000000000000000000.0-preview.1", true)]
    public async Task PreviewSelectionComparesVersionsAndNeverMixesDistributions(
        string stableVersion, string previewVersion, bool usePreview)
    {
        var entry = JsonNode.Parse(Agent)!;
        entry["version"] = stableVersion;
        entry["preview"] = new JsonObject
        {
            ["version"] = previewVersion,
            ["distribution"] = JsonNode.Parse("""{"npx":{"package":"@example/agent@preview"}}""")
        };
        var agent = await ReadAgentAsync(entry.ToJsonString());

        Assert.Same(agent.Release, agent.SelectRelease(RegistryReleaseChannel.Stable));
        var selected = Assert.IsType<RegistryRelease>(agent.SelectRelease(RegistryReleaseChannel.Preview));
        Assert.Equal(usePreview ? previewVersion : stableVersion, selected.Version);
        Assert.Equal(usePreview, selected.Distribution.BinaryTargets.Count == 0);
        Assert.Equal(usePreview, selected.Distribution.Uvx is null);
    }

    [Fact]
    public async Task PublishedExtrasAndFlattenedPreviewRequireExplicitModes()
    {
        var stable = """{"version":"1.0.0","extensions":[{"future":true}],"agents":[""" + Agent + "]}";
        var strictError = await Assert.ThrowsAsync<JsonException>(() => ReadIndexAsync(stable, RegistryIndexFormat.Schema));
        Assert.Contains("$.extensions", strictError.Message, StringComparison.Ordinal);

        var published = await ReadIndexAsync(stable, RegistryIndexFormat.PublishedStable);
        Assert.True(published.Metadata["extensions"][0].GetProperty("future").GetBoolean());
        Assert.Same(Assert.Single(published.Agents), published.FindAgent("example-agent"));
        Assert.Null(published.FindAgent("Example-Agent"));

        var prerelease = stable.Replace("\"version\": \"1.2.0\"", "\"version\": \"1.3.0-preview.1\"", StringComparison.Ordinal);
        var wrongFormat = await Assert.ThrowsAsync<JsonException>(() => ReadIndexAsync(prerelease, RegistryIndexFormat.PublishedStable));
        Assert.Contains("$.agents[0].version", wrongFormat.Message, StringComparison.Ordinal);
        var latest = Assert.Single((await ReadIndexAsync(prerelease, RegistryIndexFormat.PublishedPreview)).Agents);
        Assert.Null(latest.SelectRelease(RegistryReleaseChannel.Stable));
        Assert.Equal("1.3.0-preview.1", latest.SelectRelease(RegistryReleaseChannel.Preview)?.Version);
    }

    [Theory]
    [InlineData("id", "\"Example-Agent\"")]
    [InlineData("id", "\"0example\"")]
    [InlineData("id", "\"example_agent\"")]
    [InlineData("id", null)]
    [InlineData("name", "\"\"")]
    [InlineData("description", "null")]
    [InlineData("version", "\"v1.2.0\"")]
    [InlineData("version", "\"1.2.0\\n\"")]
    [InlineData("version", "\"1.2.0-preview.1\"")]
    [InlineData("license_url", null)]
    [InlineData("website", "\"relative/docs\"")]
    [InlineData("authors", "[42]")]
    [InlineData("distribution", "{}")]
    [InlineData("distribution", """{"docker":{}}""")]
    [InlineData("distribution.binary", "{}")]
    [InlineData("distribution.binary", """{"linux-riscv64":{"archive":"https://example.test/bin","cmd":"bin"}}""")]
    [InlineData("distribution.binary.linux-x86_64.sha256", "\"xyz\"")]
    [InlineData("distribution.binary.linux-x86_64.archive", "\"../archive\"")]
    [InlineData("distribution.binary.linux-x86_64.cmd", null)]
    [InlineData("distribution.npx.package", "\"\"")]
    [InlineData("distribution.npx.env", """{"ARGS":12}""")]
    [InlineData("distribution.uvx.args", "[true]")]
    [InlineData("distribution.uvx.extra", "{}")]
    [InlineData("preview", """{"version":"1.2.1-rc.1","distribution":{"npx":{"package":"example"}}}""")]
    [InlineData("preview", """{"version":"1.2.1-preview.1","name":"Not shared","distribution":{"npx":{"package":"example"}}}""")]
    public async Task RejectsMalformedAgentData(string path, string? replacement)
    {
        var entry = JsonNode.Parse(Agent)!;
        var keys = path.Split('.');
        var owner = (JsonObject)keys[..^1].Aggregate(entry, (node, key) => node[key]!);
        if (replacement is null)
            owner.Remove(keys[^1]);
        else
            owner[keys[^1]] = JsonNode.Parse(replacement);

        var error = await Assert.ThrowsAsync<JsonException>(() => ReadAgentAsync(entry.ToJsonString()));
        Assert.Contains("$." + path, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreservesThePinnedLicenseException()
    {
        var entry = (JsonObject)JsonNode.Parse(Agent)!;
        entry.Remove("license_url");
        entry["id"] = "dimcode";
        Assert.Null((await ReadAgentAsync(entry.ToJsonString())).LicenseUrl);
    }

    [Theory]
    [InlineData("""{"version":"v1.0.0","agents":[]}""")]
    [InlineData("""{"version":"1.0.0","agents":{}}""")]
    [InlineData("""{"version":"1.0.0"}""")]
    [InlineData("""{"version":"1.0.0","agents":[],"agents":[]}""")]
    public async Task RejectsMalformedIndex(string json) =>
        await Assert.ThrowsAsync<JsonException>(() => ReadIndexAsync(json, RegistryIndexFormat.Schema));

    [Fact]
    public async Task RejectsDuplicateAgentIds()
    {
        var error = await Assert.ThrowsAsync<JsonException>(() =>
            ReadIndexAsync("""{"version":"1.0.0","agents":[""" + Agent + "," + Agent + "]}", RegistryIndexFormat.Schema));
        Assert.Contains("$.agents[1].id", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KeepsTheExactUpstreamAssetBytes()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "upstream");
        using var pins = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "schema.lock.json")));
        var assets = pins.RootElement.GetProperty("assets").EnumerateArray().ToArray();
        Assert.Equal(3, assets.Length);
        foreach (var asset in assets)
        {
            var path = Path.Combine(dir, asset.GetProperty("path").GetString()!);
            var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            Assert.Equal(asset.GetProperty("sha256").GetString(), hash);
        }
    }

    private static async Task<RegistryAgent> ReadAgentAsync(string json)
    {
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var result = await RegistryReader.ReadAgentAsync(bytes);
        Assert.True(bytes.CanRead);
        return result;
    }

    private static async Task<RegistryIndex> ReadIndexAsync(string json, RegistryIndexFormat format)
    {
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await RegistryReader.ReadIndexAsync(bytes, format);
    }
}
