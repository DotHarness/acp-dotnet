using System.Security.Cryptography;
using System.Text.Json;

namespace Acp.ProtocolGen;

internal sealed record LockedProfile(string Id, string Namespace, string Release, int Version, string Schema, string Meta);

internal static class LockedProfiles
{
    private static readonly Dictionary<string, (int Version, string Namespace)> Known = new(StringComparer.Ordinal)
    {
        ["v1-base"] = (1, "DotHarness.Acp.V1"),
        ["v1-extended"] = (1, "DotHarness.Acp.V1.Experimental"),
        ["v2-base"] = (2, "DotHarness.Acp.V2"),
        ["v2-extended"] = (2, "DotHarness.Acp.V2.Experimental")
    };

    internal static IReadOnlyList<LockedProfile> Read(string repository)
    {
        var upstream = Path.Combine(repository, "upstream");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(upstream, "schema.lock.json")),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        var profiles = new SortedDictionary<string, LockedProfile>(StringComparer.Ordinal);
        foreach (var row in doc.RootElement.GetProperty("profiles").EnumerateArray())
        {
            var id = row.GetProperty("id").GetString() ?? throw new InvalidDataException("A profile has no ID.");
            if (!Known.TryGetValue(id, out var known) || row.GetProperty("protocolVersion").GetInt32() != known.Version)
                throw new InvalidDataException($"Unknown profile or incorrect protocol version: {id}.");
            var release = row.GetProperty("release").GetString();
            if (string.IsNullOrWhiteSpace(release))
                throw new InvalidDataException($"Profile {id} is missing its release.");
            var schema = ReadAsset(upstream, row.GetProperty("schema"));
            var meta = ReadAsset(upstream, row.GetProperty("meta"));
            if (!profiles.TryAdd(id, new(id, known.Namespace, release, known.Version, schema, meta)))
                throw new InvalidDataException($"Duplicate profile: {id}.");
        }

        if (profiles.Count != Known.Count)
            throw new InvalidDataException("The lock must contain all four protocol profiles.");
        return profiles.Values.ToArray();
    }

    private static string ReadAsset(string upstream, JsonElement entry)
    {
        var segment = entry.GetProperty("path").GetString();
        if (string.IsNullOrWhiteSpace(segment) || Path.IsPathRooted(segment))
            throw new InvalidDataException("An asset path must be relative to upstream.");
        var fullPath = Path.GetFullPath(segment, upstream);
        var relative = Path.GetRelativePath(upstream, fullPath);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                             || Path.IsPathRooted(relative))
            throw new InvalidDataException($"Asset path leaves upstream: {segment}.");

        using var stream = File.OpenRead(fullPath);
        var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!string.Equals(actual, entry.GetProperty("sha256").GetString(), StringComparison.Ordinal))
            throw new InvalidDataException($"SHA-256 mismatch for {segment}.");
        return fullPath;
    }
}
