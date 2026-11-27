using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Acp.ProtocolGen;

internal sealed record SchemaSyncResult(string V1Release, string V2Release, int UpdatedFiles);

internal static class SchemaSync
{
    private const string LockPath = "upstream/schema.lock.json";

    internal static async Task<SchemaSyncResult> RunAsync(string repository, SchemaReleaseFeed feed, string? v2Choice,
        Func<string, CancellationToken, Task> validateCandidate, CancellationToken ct)
    {
        var original = ReadPinnedFiles(repository);
        _ = LockedProfiles.Read(repository);

        var lockFile = JsonNode.Parse(original[LockPath])!.AsObject();
        if ((string?)lockFile["repository"] != SchemaReleaseFeed.Repository || (string?)lockFile["license"] != "Apache-2.0")
            throw new InvalidDataException("The lock does not identify the official Apache-2.0 upstream.");
        var pins = ReadPins(lockFile);
        var updates = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        foreach (var release in await feed.SelectAsync(v2Choice, ct))
        {
            var pin = pins[release.Tag.ProtocolVersion];
            var comparison = release.Tag.CompareTo(pin.Tag);
            if (comparison < 0)
                throw new InvalidDataException($"Refusing to downgrade {pin.Tag.Name} to {release.Tag.Name}.");

            var commit = await feed.ResolveCommitAsync(release.Tag, ct);
            if (comparison == 0)
            {
                VerifyUnchangedRelease(pin, release, commit, original);
                continue;
            }

            var version = release.Tag.ProtocolVersion;
            var downloaded = await Task.WhenAll(SchemaReleaseFeed.AssetNames.Select(async name =>
                (Name: name, Bytes: await feed.DownloadAsync($"{release.Tag.Name}/{name}", release.Assets[name], ct))));
            foreach (var (name, bytes) in downloaded)
                updates.Add(AssetPath(version, name), bytes);
            WritePin(pin, release, commit);
        }

        var v1 = (string)pins[1].Base["release"]!;
        var v2 = (string)pins[2].Base["release"]!;
        if (updates.Count == 0)
            return new(v1, v2, 0);

        var generated = GeneratedArtifacts.Build(repository, includeCode: true);
        var drift = GeneratedArtifacts.Differences(Path.Combine(repository, "generated"), generated).FirstOrDefault();
        if (drift is not null)
            throw new InvalidDataException($"Generated files differ from the current lock: {drift}. Regenerate and review them before syncing.");

        foreach (var (name, content) in generated)
            original.Add($"generated/{name}", Encoding.UTF8.GetBytes(content));

        updates.Add(LockPath, Encoding.UTF8.GetBytes(lockFile.ToJsonString(GeneratedArtifacts.Json) + "\n"));

        ct.ThrowIfCancellationRequested();
        var stage = Path.Combine(repository, $".acp-sync-{Guid.NewGuid():n}");
        var preserveStage = false;
        try
        {
            var candidateInputs = original.Where(pair => pair.Key.StartsWith("upstream/", StringComparison.Ordinal))
                .ToDictionary(pair => pair.Key, pair => updates.GetValueOrDefault(pair.Key, pair.Value), StringComparer.Ordinal);
            foreach (var (path, bytes) in candidateInputs)
            {
                var target = Path.Combine(stage, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, bytes);
            }

            var artifacts = GeneratedArtifacts.Build(stage, includeCode: true);
            GeneratedArtifacts.Write(Path.Combine(stage, "generated"), artifacts);

            await validateCandidate(stage, ct);
            var candidateDrift = GeneratedArtifacts.Differences(Path.Combine(stage, "generated"), artifacts).FirstOrDefault();
            if (candidateDrift is not null)
                throw new InvalidDataException($"Candidate validation modified generated output: {candidateDrift}.");
            EnsureUnchanged(stage, candidateInputs, "Candidate validation modified inputs");

            ct.ThrowIfCancellationRequested();
            EnsureUnchanged(repository, original, "The working copy changed during synchronization");
            var paths = original.Keys.Where(path => !File.ReadAllBytes(Path.Combine(stage, path)).AsSpan()
                                                    .SequenceEqual(original[path]))
                .OrderBy(path => path == LockPath).ThenBy(path => path, StringComparer.Ordinal).ToArray();
            Publish(repository, stage, paths);
            return new(v1, v2, paths.Length);
        }
        catch (SchemaSyncRecoveryException)
        {
            preserveStage = true;
            throw;
        }
        finally
        {
            if (!preserveStage && Directory.Exists(stage))
            {
                try { Directory.Delete(stage, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not remove synchronization scratch directory: {stage}. {error.Message}");
                }
            }
        }
    }

    private static Dictionary<string, byte[]> ReadPinnedFiles(string repository)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [LockPath] = File.ReadAllBytes(Path.Combine(repository, LockPath))
        };

        foreach (var version in new[] { 1, 2 })
        foreach (var name in SchemaReleaseFeed.AssetNames)
        {
            var path = AssetPath(version, name);
            files.Add(path, File.ReadAllBytes(Path.Combine(repository, path)));
        }

        return files;
    }

    private static Dictionary<int, SchemaPin> ReadPins(JsonObject lockFile)
    {
        var profiles = lockFile["profiles"]!.AsArray().Select(item => item!.AsObject())
            .ToDictionary(item => (string)item["id"]!, StringComparer.Ordinal);
        var pins = new Dictionary<int, SchemaPin>();
        foreach (var version in new[] { 1, 2 })
        {
            var @base = profiles[$"v{version}-base"];
            var extended = profiles[$"v{version}-extended"];
            ValidateAssetPaths(@base, version, "");
            ValidateAssetPaths(extended, version, ".unstable");

            var tag = SchemaTag.Parse((string?)@base["release"]);
            var commit = (string?)@base["upstreamCommit"];
            if (tag is null || tag.ProtocolVersion != version || (version == 1 && tag.IsPreview)
                || tag.Name != (string?)extended["release"] || commit != (string?)extended["upstreamCommit"]
                || commit is not { Length: 40 } || commit.Any(character => character is not (>= 'a' and <= 'f' or >= '0' and <= '9')))
                throw new InvalidDataException($"Inconsistent pins for protocol v{version}.");

            pins.Add(version, new(tag, commit, @base, extended));
        }

        return pins;
    }

    private static void ValidateAssetPaths(JsonObject profile, int version, string variant)
    {
        if ((string?)profile["schema"]!["path"] != $"v{version}/schema{variant}.json"
            || (string?)profile["meta"]!["path"] != $"v{version}/meta{variant}.json")
            throw new InvalidDataException($"Unexpected upstream asset paths in {profile["id"]}.");
    }

    private static void VerifyUnchangedRelease(SchemaPin pin, SchemaRelease release, string commit,
        IReadOnlyDictionary<string, byte[]> original)
    {
        if (pin.Commit != commit || PinnedAssets(pin).Any(asset =>
            release.Assets[asset.Name].Sha256 != (string?)asset.Entry["sha256"]
            || release.Assets[asset.Name].Size != original[AssetPath(pin.Tag.ProtocolVersion, asset.Name)].Length))
            throw new InvalidDataException($"Pinned upstream release {pin.Tag.Name} changed after it was locked.");
    }

    private static void WritePin(SchemaPin pin, SchemaRelease release, string commit)
    {
        foreach (var row in new[] { pin.Base, pin.Extended })
        {
            row["release"] = release.Tag.Name;
            row["upstreamCommit"] = commit;
        }

        foreach (var (name, entry) in PinnedAssets(pin))
            entry["sha256"] = release.Assets[name].Sha256;
    }

    private static IEnumerable<(string Name, JsonNode Entry)> PinnedAssets(SchemaPin pin)
    {
        yield return ("schema.json", pin.Base["schema"]!);
        yield return ("meta.json", pin.Base["meta"]!);
        yield return ("schema.unstable.json", pin.Extended["schema"]!);
        yield return ("meta.unstable.json", pin.Extended["meta"]!);
    }

    private static string AssetPath(int version, string name) => $"upstream/v{version}/{name}";

    private static void EnsureUnchanged(string repository, IReadOnlyDictionary<string, byte[]> original, string message)
    {
        foreach (var (path, bytes) in original)
        {
            if (!File.ReadAllBytes(Path.Combine(repository, path)).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException($"{message}: {path}.");
        }
    }

    private static void Publish(string repository, string stage, IReadOnlyList<string> paths)
    {
        var backup = Path.Combine(stage, "backup");
        Directory.CreateDirectory(backup);
        var replaced = new Stack<(string Target, string Backup)>();
        try
        {
            foreach (var path in paths)
            {
                var target = Path.Combine(repository, path);
                var saved = Path.Combine(backup, path);
                Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                replaced.Push((target, saved));
                File.Replace(Path.Combine(stage, path), target, saved);
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (var (target, saved) in replaced)
            {
                try
                {
                    if (File.Exists(saved))
                        File.Move(saved, target, overwrite: true);
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count > 1)
                throw new SchemaSyncRecoveryException(stage, new AggregateException(errors));
            throw;
        }
    }

    private sealed record SchemaPin(SchemaTag Tag, string Commit, JsonObject Base, JsonObject Extended);

    private sealed class SchemaSyncRecoveryException(string stage, Exception inner)
        : IOException($"Synchronization could not restore all replaced files; backups are in {stage}.", inner);
}
