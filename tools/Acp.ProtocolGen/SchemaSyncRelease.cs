using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Acp.ProtocolGen;

internal sealed record SchemaTag(string Name, Version Version, string[] PreRelease) : IComparable<SchemaTag>
{
    private static readonly Regex Format = new(
        @"\Aschema-v([12])\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal int ProtocolVersion => Version.Major;

    internal bool IsPreview => PreRelease.Length != 0;

    internal static SchemaTag? Parse(string? name)
    {
        if (name is null)
            return null;

        var match = Format.Match(name);
        if (!match.Success || !System.Version.TryParse($"{match.Groups[1]}.{match.Groups[2]}.{match.Groups[3]}", out var version))
            return null;

        var identifiers = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : [];
        if (identifiers.Any(part => part.Length > 1 && part[0] == '0' && IsNumeric(part)))
            return null;
        return new(name, version, identifiers);
    }

    public int CompareTo(SchemaTag? other)
    {
        if (other is null)
            return 1;
        var comparison = Version.CompareTo(other.Version);
        if (comparison != 0)
            return comparison;
        if (!IsPreview || !other.IsPreview)
            return other.IsPreview.CompareTo(IsPreview);

        for (var i = 0; i < Math.Min(PreRelease.Length, other.PreRelease.Length); i++)
        {
            var left = PreRelease[i];
            var right = other.PreRelease[i];
            var leftNumber = IsNumeric(left);
            var rightNumber = IsNumeric(right);
            comparison = leftNumber != rightNumber ? rightNumber.CompareTo(leftNumber)
                : leftNumber && left.Length != right.Length ? left.Length.CompareTo(right.Length)
                : string.CompareOrdinal(left, right);
            if (comparison != 0)
                return comparison;
        }

        return PreRelease.Length.CompareTo(other.PreRelease.Length);
    }

    private static bool IsNumeric(string value) => value.All(char.IsAsciiDigit);
}

internal sealed record SchemaRelease(SchemaTag Tag, IReadOnlyDictionary<string, SchemaAsset> Assets);

internal sealed record SchemaAsset(Uri Download, int Size, string Sha256);

internal sealed class SchemaReleaseFeed(HttpClient client, string? token)
{
    internal const string Repository = "https://github.com/agentclientprotocol/agent-client-protocol";
    private const string Api = "https://api.github.com/repos/agentclientprotocol/agent-client-protocol";
    private const int PageSize = 100;
    private const int MaxAssetBytes = 16 * 1024 * 1024;

    internal static IReadOnlyList<string> AssetNames { get; } =
        ["schema.json", "meta.json", "schema.unstable.json", "meta.unstable.json"];

    internal async Task<IReadOnlyList<SchemaRelease>> SelectAsync(string? v2Choice, CancellationToken ct)
    {
        SchemaTag? exactV2 = null;
        if (v2Choice is not (null or "latest-preview"))
        {
            exactV2 = SchemaTag.Parse(v2Choice);
            if (exactV2 is not { ProtocolVersion: 2 })
                throw new InvalidDataException("Select a schema-v2 release tag or latest-preview.");
        }

        (SchemaTag Tag, JsonElement Release)? v1 = null;
        (SchemaTag Tag, JsonElement Release)? v2 = null;
        for (var page = 1; ; page++)
        {
            using var doc = await ReadApiAsync(
                $"/releases?per_page={PageSize}&page={page.ToString(CultureInfo.InvariantCulture)}", ct);

            foreach (var release in doc.RootElement.EnumerateArray())
            {
                var tag = PublishedTag(release);
                if (tag is { ProtocolVersion: 1, IsPreview: false } && tag.CompareTo(v1?.Tag) > 0)
                    v1 = (tag, release.Clone());
                if (v2Choice == "latest-preview" && tag is { ProtocolVersion: 2, IsPreview: true } && tag.CompareTo(v2?.Tag) > 0)
                    v2 = (tag, release.Clone());
            }

            if (doc.RootElement.GetArrayLength() < PageSize)
                break;
        }

        if (v1 is null)
            throw new InvalidDataException("No published stable schema-v1 release was found.");

        var selected = new List<SchemaRelease> { ReadRelease(v1.Value.Tag, v1.Value.Release) };
        if (exactV2 is not null)
        {
            using var doc = await ReadApiAsync($"/releases/tags/{exactV2.Name}", ct);
            if (PublishedTag(doc.RootElement)?.Name != exactV2.Name)
                throw new InvalidDataException($"Invalid or unpublished release: {exactV2.Name}.");
            selected.Add(ReadRelease(exactV2, doc.RootElement));
        }
        else if (v2Choice == "latest-preview")
        {
            if (v2 is null)
                throw new InvalidDataException("No published schema-v2 preview release was found.");
            selected.Add(ReadRelease(v2.Value.Tag, v2.Value.Release));
        }

        return selected;
    }

    internal async Task<string> ResolveCommitAsync(SchemaTag tag, CancellationToken ct)
    {
        using var reference = await ReadApiAsync($"/git/ref/tags/{tag.Name}", ct);
        if (reference.RootElement.GetProperty("ref").GetString() != $"refs/tags/{tag.Name}")
            throw new InvalidDataException($"Unexpected Git ref for {tag.Name}.");

        var target = reference.RootElement.GetProperty("object").Clone();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var sha = target.GetProperty("sha").GetString();
            if (!IsLowerHex(sha, 40) || !visited.Add(sha!))
                throw new InvalidDataException($"Invalid Git tag target for {tag.Name}.");

            switch (target.GetProperty("type").GetString())
            {
                case "commit":
                    return sha!;
                case "tag":
                    using (var annotated = await ReadApiAsync($"/git/tags/{sha}", ct))
                    {
                        if (annotated.RootElement.GetProperty("sha").GetString() != sha)
                            throw new InvalidDataException($"Unexpected annotated tag object for {tag.Name}.");
                        target = annotated.RootElement.GetProperty("object").Clone();
                    }
                    break;
                default:
                    throw new InvalidDataException($"Git tag {tag.Name} does not point to a commit.");
            }
        }
    }

    internal async Task<byte[]> DownloadAsync(string name, SchemaAsset asset, CancellationToken ct)
    {
        var uri = asset.Download;
        for (var redirects = 0; redirects <= 4; redirects++)
        {
            using var response = await GetAsync(uri, api: false, ct);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = response.Headers.Location;
                if (location is null || !location.IsAbsoluteUri || !IsReleaseCdn(location))
                    throw new InvalidDataException($"Untrusted download redirect for {name}.");
                uri = location;
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != asset.Size)
                throw new InvalidDataException($"Size mismatch for {name}.");

            var bytes = new byte[asset.Size];
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            try
            {
                await stream.ReadExactlyAsync(bytes, ct);
            }
            catch (EndOfStreamException error)
            {
                throw new InvalidDataException($"Size mismatch for {name}.", error);
            }
            if (await stream.ReadAsync(new byte[1], ct) != 0)
                throw new InvalidDataException($"Size mismatch for {name}.");
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != asset.Sha256)
                throw new InvalidDataException($"SHA-256 mismatch for {name}.");
            return bytes;
        }

        throw new InvalidDataException($"Too many download redirects for {name}.");
    }

    private static SchemaTag? PublishedTag(JsonElement release)
    {
        var tag = SchemaTag.Parse(release.GetProperty("tag_name").GetString());
        return tag is not null && !release.GetProperty("draft").GetBoolean()
            && release.GetProperty("prerelease").GetBoolean() == tag.IsPreview ? tag : null;
    }

    private static SchemaRelease ReadRelease(SchemaTag tag, JsonElement release)
    {
        var assets = new Dictionary<string, SchemaAsset>(StringComparer.Ordinal);
        foreach (var item in release.GetProperty("assets").EnumerateArray())
        {
            var name = item.GetProperty("name").GetString();
            if (name is null || !AssetNames.Contains(name, StringComparer.Ordinal))
                continue;

            var expected = new Uri($"{Repository}/releases/download/{tag.Name}/{name}");
            if (item.GetProperty("browser_download_url").GetString() != expected.AbsoluteUri)
                throw new InvalidDataException($"Untrusted download URL for {tag.Name}/{name}.");
            if (item.GetProperty("state").GetString() != "uploaded")
                throw new InvalidDataException($"Asset {tag.Name}/{name} has not been uploaded.");

            var digest = item.GetProperty("digest").GetString();
            if (digest is null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !IsLowerHex(digest[7..], 64))
                throw new InvalidDataException($"Missing or invalid SHA-256 for {tag.Name}/{name}.");
            if (!item.GetProperty("size").TryGetInt32(out var size) || size is <= 0 or > MaxAssetBytes)
                throw new InvalidDataException($"Invalid size for {tag.Name}/{name}.");
            if (!assets.TryAdd(name, new SchemaAsset(expected, size, digest[7..])))
                throw new InvalidDataException($"Duplicate asset {tag.Name}/{name}.");
        }

        if (assets.Count != AssetNames.Count)
            throw new InvalidDataException($"Incomplete schema assets for {tag.Name}.");
        return new(tag, assets);
    }

    private async Task<JsonDocument> ReadApiAsync(string path, CancellationToken ct)
    {
        using var response = await GetAsync(new Uri(Api + path), api: true, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { AllowDuplicateProperties = false }, ct);
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, bool api, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("DotHarness-Acp-ProtocolGen");
        if (api)
        {
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.RequestMessage?.RequestUri is { } effective && effective != uri)
        {
            response.Dispose();
            throw new InvalidDataException("An unexpected automatic redirect was followed.");
        }

        return response;
    }

    private static bool IsReleaseCdn(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
        && uri.IdnHost is "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    private static bool IsLowerHex(string? value, int length) =>
        value?.Length == length && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
