using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Acp.ProtocolGen.Tests;

public sealed class SchemaSyncTests
{
    private const string V1Pin = "schema-v1.35.0";
    private const string V2Pin = "schema-v2.0.0-beta.4";
    private const string V1Commit = "065b57951b6b2a91ac5eddd249e145d1f6d54545";
    private const string V2Commit = "840484ff59b3deb1314d1a74e351cd16ef052b30";
    private const string CandidateCommit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Annotation = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string RegistryPath = "upstream/registry/registry.lock.json";
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "upstream");

    [Fact]
    public async Task UsesHighestStableV1AcrossPagesAndLeavesV2AndRegistryIndependent()
    {
        using var repo = new RepositoryFixture();
        var before = Snapshot(repo.Path);
        var latest = Release.FromFixture("schema-v1.36.0", CandidateCommit, annotated: true);
        var asset = latest.Assets["schema.json"];
        var downloaded = asset.Bytes.Concat("\r\n"u8.ToArray()).ToArray();
        latest.Assets["schema.json"] = FakeAsset.Create(asset.Browser, downloaded) with
        {
            Redirect = "https://release-assets.githubusercontent.com/github-production-release-asset/fixture?sig=fixture"
        };
        using var feed = new FakeFeed([.. Enumerable.Range(1, 97).Select(n => $"unrelated-v{n}"),
                                      V1Pin, "schema-v1.99.0-beta.7", "schema-v2.2.0-beta.5"],
            [latest, Release.FromFixture(V1Pin, V1Commit)]);
        var result = await RunAsync(repo.Path, feed, null, (candidate, _) =>
        {
            Assert.Equal(before, Snapshot(repo.Path, ignoreScratch: true));
            Assert.Equal(4, LockedProfiles.Read(candidate).Count);
            Assert.Equal(latest.Name, ReadPin(candidate, "v1-base").Release);
            Assert.Equal(V2Pin, ReadPin(candidate, "v2-extended").Release);
            Assert.All(new[] { "v1-base", "v1-extended", "v2-base", "v2-extended" },
                profile => Assert.True(File.Exists(Path.Combine(candidate, "generated", profile, "Dtos.g.cs"))));
            return Task.CompletedTask;
        });

        Assert.Equal(latest.Name, result.V1Release);
        Assert.Equal(V2Pin, result.V2Release);
        Assert.Equal(4, result.UpdatedFiles);
        Assert.Equal(downloaded, File.ReadAllBytes(Path.Combine(repo.Path, "upstream", "v1", "schema.json")));
        Assert.Equal((latest.Name, CandidateCommit), ReadPin(repo.Path, "v1-extended"));
        Assert.Equal((V2Pin, V2Commit), ReadPin(repo.Path, "v2-base"));
        Assert.Equal("independent lock", File.ReadAllText(Path.Combine(repo.Path, RegistryPath)));
        Assert.Contains(feed.Requests, request => request.Contains("page=2", StringComparison.Ordinal));
        Assert.Contains(feed.Requests, request => request.EndsWith("/git/tags/" + Annotation, StringComparison.Ordinal));
        Assert.DoesNotContain(feed.Requests, request => request.Contains("/git/ref/tags/schema-v2", StringComparison.Ordinal));
        AssertNoScratch(repo.Path);
    }

    [Theory]
    [InlineData("latest-preview", "schema-v2.0.0-beta.10")]
    [InlineData("schema-v2.0.0-beta.9", "schema-v2.0.0-beta.9")]
    public async Task SelectsV2PreviewBySemVerOrExactTag(string choice, string expected)
    {
        using var repo = new RepositoryFixture();
        using var feed = new FakeFeed([],
        [
            Release.FromFixture("schema-v2.0.0-beta.9", CandidateCommit),
            Release.FromFixture(V1Pin, V1Commit),
            Release.FromFixture("schema-v2.0.0", CandidateCommit),
            Release.FromFixture("schema-v2.0.0-beta.10", CandidateCommit)
        ]);

        var result = await RunAsync(repo.Path, feed, choice);

        Assert.Equal(V1Pin, result.V1Release);
        Assert.Equal(expected, result.V2Release);
        Assert.Equal((expected, CandidateCommit), ReadPin(repo.Path, "v2-base"));
        Assert.Equal((expected, CandidateCommit), ReadPin(repo.Path, "v2-extended"));
    }

    [Theory]
    [InlineData("digest", "SHA-256 mismatch")]
    [InlineData("size", "Size mismatch")]
    [InlineData("url", "Untrusted download URL")]
    [InlineData("redirect", "Untrusted download redirect")]
    [InlineData("schema", "")]
    public async Task RejectsCorruptOrUntrustedUpdatesWithoutChangingCheckout(string failure, string diagnostic)
    {
        using var repo = new RepositoryFixture();
        var before = Snapshot(repo.Path);
        var release = Release.FromFixture("schema-v1.36.0", CandidateCommit);
        var asset = release.Assets["schema.json"];
        release.Assets["schema.json"] = failure switch
        {
            "digest" => asset with { Digest = new string('0', 64) },
            "size" => asset with { Size = asset.Size + 1 },
            "url" => asset with { Browser = "https://example.invalid/schema.json" },
            "redirect" => asset with { Redirect = "https://example.invalid/schema.json" },
            "schema" => FakeAsset.Create(asset.Browser, "{}"u8.ToArray()),
            _ => throw new ArgumentException(failure)
        };
        using var feed = new FakeFeed([], [release]);

        var error = await Record.ExceptionAsync(() => RunAsync(repo.Path, feed, null,
            (_, _) => throw new Exception("The invalid update must not run the candidate check.")));

        Assert.NotNull(error);
        Assert.True(error is InvalidDataException or KeyNotFoundException or JsonException, error.ToString());
        if (diagnostic.Length != 0)
            Assert.Contains(diagnostic, error.Message);
        Assert.Equal(before, Snapshot(repo.Path));
        AssertNoScratch(repo.Path);
    }

    [Fact]
    public async Task CandidateCompileFailureDoesNotPublishEvenAValidUpdate()
    {
        using var repo = new RepositoryFixture();
        var before = Snapshot(repo.Path);
        using var feed = new FakeFeed([], [Release.FromFixture("schema-v1.36.0", CandidateCommit)]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => RunAsync(repo.Path, feed, null, (stage, _) =>
        {
            Assert.Equal("schema-v1.36.0", ReadPin(stage, "v1-base").Release);
            throw new InvalidDataException("Compile failed.");
        }));

        Assert.Equal("Compile failed.", error.Message);
        Assert.Equal(before, Snapshot(repo.Path));
        AssertNoScratch(repo.Path);
    }

    [Fact]
    public async Task RejectsChangedGeneratedFilesInsteadOfOverwritingThem()
    {
        using var repo = new RepositoryFixture();
        var edited = Path.Combine(repo.Path, "generated", "v1-base", "Dtos.g.cs");
        File.AppendAllText(edited, "// local edit\n");
        var before = Snapshot(repo.Path);
        using var feed = new FakeFeed([], [Release.FromFixture("schema-v1.36.0", CandidateCommit)]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => RunAsync(repo.Path, feed, null,
            (_, _) => throw new Exception("Must not validate a candidate over local edits.")));

        Assert.Contains("Generated files differ", error.Message);
        Assert.Equal(before, Snapshot(repo.Path));
        AssertNoScratch(repo.Path);
    }

    [Fact]
    public async Task RefusesATagThatChangedAfterLocking()
    {
        using var repo = new RepositoryFixture();
        var before = Snapshot(repo.Path);
        using var feed = new FakeFeed([], [Release.FromFixture(V1Pin, CandidateCommit)]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => RunAsync(repo.Path, feed, null));

        Assert.Contains("changed after it was locked", error.Message);
        Assert.Equal(before, Snapshot(repo.Path));
        Assert.DoesNotContain(feed.Requests, request => request.Contains("/releases/download/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AlreadyPinnedReleaseDoesNotDownloadOrRegenerate()
    {
        using var repo = new RepositoryFixture();
        var before = Snapshot(repo.Path);
        using var feed = new FakeFeed([], [Release.FromFixture(V1Pin, V1Commit)]);
        var result = await RunAsync(repo.Path, feed, null, (_, _) => throw new Exception("Nothing changed."));

        Assert.Equal(0, result.UpdatedFiles);
        Assert.Equal(before, Snapshot(repo.Path));
        Assert.DoesNotContain(feed.Requests, request => request.Contains("/releases/download/", StringComparison.Ordinal));
    }

    private static async Task<SchemaSyncResult> RunAsync(string root, FakeFeed feed, string? choice,
        Func<string, CancellationToken, Task>? validate = null)
    {
        using var client = new HttpClient(feed, disposeHandler: false);
        return await SchemaSync.RunAsync(root, new SchemaReleaseFeed(client, "fixture-token"), choice,
            validate ?? ((_, _) => Task.CompletedTask), CancellationToken.None);
    }

    private static (string Release, string Commit) ReadPin(string root, string id)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "upstream", "schema.lock.json")));
        var row = Assert.Single(doc.RootElement.GetProperty("profiles").EnumerateArray(),
            row => row.GetProperty("id").GetString() == id);
        return (row.GetProperty("release").GetString()!, row.GetProperty("upstreamCommit").GetString()!);
    }

    private static string[] Snapshot(string root, bool ignoreScratch = false) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => (Relative: Path.GetRelativePath(root, path), Path: path))
            .Where(entry => !ignoreScratch || !entry.Relative.StartsWith(".acp-sync-", StringComparison.Ordinal))
            .OrderBy(entry => entry.Relative, StringComparer.Ordinal)
            .Select(entry => $"{entry.Relative} {Digest(File.ReadAllBytes(entry.Path))}").ToArray();

    private static void AssertNoScratch(string root) => Assert.Empty(Directory.EnumerateDirectories(root, ".acp-sync-*"));

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed class RepositoryFixture : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("acp-schema-sync-test-").FullName;

        internal RepositoryFixture()
        {
            foreach (var path in Directory.EnumerateFiles(Fixture, "*", SearchOption.AllDirectories))
            {
                var target = System.IO.Path.Combine(Path, "upstream", System.IO.Path.GetRelativePath(Fixture, path));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                File.Copy(path, target);
            }

            var registry = System.IO.Path.Combine(Path, RegistryPath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(registry)!);
            File.WriteAllText(registry, "independent lock");
            GeneratedArtifacts.Write(System.IO.Path.Combine(Path, "generated"), GeneratedArtifacts.Build(Path, true));
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed record Release(string Name, string Commit, bool Annotated, Dictionary<string, FakeAsset> Assets)
    {
        internal static Release FromFixture(string name, string commit, bool annotated = false)
        {
            var version = name.StartsWith("schema-v1", StringComparison.Ordinal) ? "v1" : "v2";
            return new(name, commit, annotated, SchemaReleaseFeed.AssetNames.ToDictionary(asset => asset,
                asset => FakeAsset.Create($"{SchemaReleaseFeed.Repository}/releases/download/{name}/{asset}",
                    File.ReadAllBytes(Path.Combine(Fixture, version, asset))), StringComparer.Ordinal));
        }

        internal object Metadata() => new
        {
            tag_name = Name,
            draft = false,
            prerelease = Name.IndexOf('-', "schema-v".Length) >= 0,
            assets = Assets.Select(pair => new
            {
                name = pair.Key,
                state = "uploaded",
                browser_download_url = pair.Value.Browser,
                digest = "sha256:" + pair.Value.Digest,
                size = pair.Value.Size
            })
        };
    }

    private sealed record FakeAsset(string Browser, string Digest, int Size, byte[] Bytes, string? Redirect = null)
    {
        internal static FakeAsset Create(string browser, byte[] bytes) =>
            new(browser, SchemaSyncTests.Digest(bytes), bytes.Length, bytes);
    }

    private sealed class FakeFeed(string[] firstPageTags, Release[] releases) : HttpMessageHandler
    {
        internal ConcurrentBag<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            Requests.Add(uri.AbsoluteUri);
            Assert.Equal("https", uri.Scheme);
            if (uri.Host == "api.github.com")
            {
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal("fixture-token", request.Headers.Authorization?.Parameter);
                var path = uri.AbsolutePath["/repos/agentclientprotocol/agent-client-protocol".Length..];
                if (path == "/releases")
                {
                    if (uri.Query.EndsWith("page=1", StringComparison.Ordinal) && firstPageTags.Length == 100)
                        return Json(firstPageTags.Select(tag =>
                            releases.FirstOrDefault(candidate => candidate.Name == tag)?.Metadata()
                            ?? new { tag_name = tag, draft = false, prerelease = true }));
                    if (uri.Query.EndsWith("page=1", StringComparison.Ordinal) || uri.Query.EndsWith("page=2", StringComparison.Ordinal))
                        return Json(releases.Select(release => release.Metadata()));
                    return Json(Array.Empty<object>());
                }

                const string ReleaseTagPath = "/releases/tags/";
                if (path.StartsWith(ReleaseTagPath, StringComparison.Ordinal))
                    return Json(releases.Single(release => release.Name == path[ReleaseTagPath.Length..]).Metadata());
                const string RefPath = "/git/ref/tags/";
                if (path.StartsWith(RefPath, StringComparison.Ordinal))
                {
                    var release = releases.Single(release => release.Name == path[RefPath.Length..]);
                    return Json(new { @ref = $"refs/tags/{release.Name}", @object = new
                    {
                        type = release.Annotated ? "tag" : "commit",
                        sha = release.Annotated ? Annotation : release.Commit
                    } });
                }

                if (path == "/git/tags/" + Annotation)
                    return Json(new { sha = Annotation, @object = new { type = "commit", sha = releases.Single(r => r.Annotated).Commit } });
            }
            else if (uri.Host == "github.com")
            {
                Assert.Null(request.Headers.Authorization);
                var segments = uri.AbsolutePath.Split('/');
                var release = releases.Single(item => item.Name == segments[^2]);
                var asset = release.Assets[segments[^1]];
                if (asset.Redirect is { } redirect)
                {
                    var response = new HttpResponseMessage(HttpStatusCode.Found);
                    response.Headers.Location = new Uri(redirect);
                    return Task.FromResult(response);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(asset.Bytes) });
            }

            else if (uri.Host == "release-assets.githubusercontent.com")
            {
                Assert.Null(request.Headers.Authorization);
                var asset = releases.SelectMany(release => release.Assets.Values)
                    .Single(asset => asset.Redirect == uri.AbsoluteUri);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(asset.Bytes) });
            }

            throw new InvalidOperationException($"Unexpected request: {uri}.");
        }

        private static Task<HttpResponseMessage> Json(object payload) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            });
    }
}
