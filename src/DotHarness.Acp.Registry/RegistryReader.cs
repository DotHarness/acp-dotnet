using System.Collections.ObjectModel;
using System.Text.Json;

namespace DotHarness.Acp.Registry;

public static partial class RegistryReader
{
    private static readonly JsonDocumentOptions DocumentOptions = new() { AllowDuplicateProperties = false };

    public static async Task<RegistryIndex> ReadIndexAsync(
        Stream source, RegistryIndexFormat format = RegistryIndexFormat.Schema, CancellationToken ct = default)
    {
        ValidateFormat(format);
        using var document = await JsonDocument.ParseAsync(source, DocumentOptions, ct).ConfigureAwait(false);
        var root = document.RootElement;
        Expect(root, JsonValueKind.Object, "$");
        if (format == RegistryIndexFormat.Schema)
            ExpectProperties(root, "$", "version", "agents");

        var version = String(root, "version", "$", required: true)!;
        if (!RegistryVersions.IndexPattern().IsMatch(version))
            throw Error("$.version", "must begin with a numeric X.Y.Z version");

        var agents = root.GetPropertyOrDefault("agents");
        Expect(agents, JsonValueKind.Array, "$.agents");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<RegistryAgent>();
        foreach (var entry in agents.EnumerateArray())
        {
            var path = $"$.agents[{entries.Count}]";
            var agent = ReadAgent(entry, path, allowPreviewVersion: format == RegistryIndexFormat.PublishedPreview);
            if (!seen.Add(agent.Id))
                throw Error(path + ".id", "duplicates an earlier agent ID");
            entries.Add(agent);
        }

        return new(version, entries.AsReadOnly(), Metadata(root, "version", "agents"));
    }

    public static async Task<RegistryAgent> ReadAgentAsync(Stream source, CancellationToken ct = default)
    {
        using var document = await JsonDocument.ParseAsync(source, DocumentOptions, ct).ConfigureAwait(false);
        return ReadAgent(document.RootElement, "$", allowPreviewVersion: false);
    }

    internal static void ValidateFormat(RegistryIndexFormat format)
    {
        if (format is not (RegistryIndexFormat.Schema or RegistryIndexFormat.PublishedStable or RegistryIndexFormat.PublishedPreview))
            throw new ArgumentOutOfRangeException(nameof(format));
    }

    private static RegistryAgent ReadAgent(JsonElement value, string path, bool allowPreviewVersion)
    {
        Expect(value, JsonValueKind.Object, path);
        var id = String(value, "id", path, required: true)!;
        if (!AgentIdPattern().IsMatch(id))
            throw Error(path + ".id", "must start with a lowercase ASCII letter and contain only lowercase ASCII letters, digits, or hyphens");

        return new()
        {
            Id = id,
            Name = String(value, "name", path, required: true, nonempty: true)!,
            Description = String(value, "description", path, required: true, nonempty: true)!,
            Release = ReadRelease(value, path, allowPreviewVersion),
            Preview = ReadPreview(value, path),
            Repository = UriProperty(value, "repository", path),
            Website = UriProperty(value, "website", path),
            Authors = Strings(value, "authors", path),
            License = String(value, "license", path),
            LicenseUrl = UriProperty(value, "license_url", path, required: id != "dimcode"),
            Icon = String(value, "icon", path),
            Metadata = Metadata(value, "id", "name", "version", "description", "distribution", "preview",
                "repository", "website", "authors", "license", "license_url", "icon")
        };
    }

    private static RegistryRelease? ReadPreview(JsonElement agent, string path)
    {
        if (!agent.TryGetProperty("preview", out var preview))
            return null;

        path += ".preview";
        Expect(preview, JsonValueKind.Object, path);
        ExpectProperties(preview, path, "version", "distribution");
        return ReadRelease(preview, path, allowPreviewVersion: true);
    }

    private static RegistryRelease ReadRelease(JsonElement value, string path, bool allowPreviewVersion)
    {
        var version = String(value, "version", path, required: true)!;
        var pattern = allowPreviewVersion ? RegistryVersions.PreviewPattern() : RegistryVersions.StablePattern();
        if (!pattern.IsMatch(version))
            throw Error(path + ".version", allowPreviewVersion ? "must be X.Y.Z or X.Y.Z-preview.N" : "must be X.Y.Z");

        var distribution = ReadDistribution(value.GetPropertyOrDefault("distribution"), path + ".distribution");
        return new(version, distribution);
    }

    private static RegistryDistribution ReadDistribution(JsonElement value, string path)
    {
        Expect(value, JsonValueKind.Object, path);
        ExpectProperties(value, path, "binary", "npx", "uvx");
        if (!value.EnumerateObject().Any())
            throw Error(path, "must include at least one distribution");

        return new(
            value.TryGetProperty("binary", out var binary)
                ? ReadBinary(binary, path + ".binary")
                : ReadOnlyDictionary<RegistryPlatform, RegistryBinaryTarget>.Empty,
            value.TryGetProperty("npx", out var npx) ? ReadPackage(npx, path + ".npx") : null,
            value.TryGetProperty("uvx", out var uvx) ? ReadPackage(uvx, path + ".uvx") : null);
    }

    private static IReadOnlyDictionary<RegistryPlatform, RegistryBinaryTarget> ReadBinary(JsonElement value, string path)
    {
        Expect(value, JsonValueKind.Object, path);
        var targets = new Dictionary<RegistryPlatform, RegistryBinaryTarget>();
        foreach (var target in value.EnumerateObject())
        {
            var targetPath = path + "." + target.Name;
            var platform = target.Name switch
            {
                "darwin-aarch64" => RegistryPlatform.MacOSArm64,
                "darwin-x86_64" => RegistryPlatform.MacOSX64,
                "linux-aarch64" => RegistryPlatform.LinuxArm64,
                "linux-aarch64-musl" => RegistryPlatform.LinuxArm64Musl,
                "linux-x86_64" => RegistryPlatform.LinuxX64,
                "linux-x86_64-musl" => RegistryPlatform.LinuxX64Musl,
                "windows-aarch64" => RegistryPlatform.WindowsArm64,
                "windows-x86_64" => RegistryPlatform.WindowsX64,
                _ => throw Error(targetPath, "is not a supported platform key")
            };
            targets.Add(platform, ReadBinaryTarget(target.Value, targetPath));
        }

        if (targets.Count == 0)
            throw Error(path, "must include at least one platform target");
        return new ReadOnlyDictionary<RegistryPlatform, RegistryBinaryTarget>(targets);
    }

    private static RegistryBinaryTarget ReadBinaryTarget(JsonElement value, string path)
    {
        Expect(value, JsonValueKind.Object, path);
        ExpectProperties(value, path, "archive", "cmd", "sha256", "args", "env");
        var sha256 = String(value, "sha256", path);
        if (sha256 is not null && (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)))
            throw Error(path + ".sha256", "must contain 64 hexadecimal digits");

        return new(UriProperty(value, "archive", path, required: true)!,
            String(value, "cmd", path, required: true)!, sha256, Strings(value, "args", path), Environment(value, path));
    }

    private static RegistryPackageTarget ReadPackage(JsonElement value, string path)
    {
        Expect(value, JsonValueKind.Object, path);
        ExpectProperties(value, path, "package", "args", "env");
        return new(String(value, "package", path, required: true, nonempty: true)!,
            Strings(value, "args", path), Environment(value, path));
    }

    private static IReadOnlyDictionary<string, string> Environment(JsonElement owner, string path)
    {
        if (!owner.TryGetProperty("env", out var value))
            return ReadOnlyDictionary<string, string>.Empty;

        path += ".env";
        Expect(value, JsonValueKind.Object, path);
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var variable in value.EnumerateObject())
        {
            Expect(variable.Value, JsonValueKind.String, path + "." + variable.Name);
            flags.Add(variable.Name, variable.Value.GetString()!);
        }

        return new ReadOnlyDictionary<string, string>(flags);
    }

    private static IReadOnlyList<string> Strings(JsonElement owner, string name, string path)
    {
        if (!owner.TryGetProperty(name, out var value))
            return [];

        path += "." + name;
        Expect(value, JsonValueKind.Array, path);
        var values = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            Expect(item, JsonValueKind.String, $"{path}[{values.Count}]");
            values.Add(item.GetString()!);
        }

        return values.AsReadOnly();
    }

    private static string? String(JsonElement owner, string name, string path, bool required = false, bool nonempty = false)
    {
        if (!owner.TryGetProperty(name, out var value))
            return required ? throw Error(path + "." + name, "is missing") : null;

        Expect(value, JsonValueKind.String, path + "." + name);
        var text = value.GetString()!;
        if (nonempty && text.Length == 0)
            throw Error(path + "." + name, "must not be empty");
        return text;
    }

    private static Uri? UriProperty(JsonElement owner, string name, string path, bool required = false)
    {
        var value = String(owner, name, path, required);
        if (value is null)
            return null;
        if (!value.All(char.IsAscii) || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString())
            throw Error(path + "." + name, "must be an absolute URI");
        return uri;
    }

    private static void Expect(JsonElement element, JsonValueKind kind, string path)
    {
        if (element.ValueKind != kind)
            throw Error(path, $"must be a JSON {kind.ToString().ToLowerInvariant()}");
    }

    private static void ExpectProperties(JsonElement value, string path, params string[] allowed)
    {
        foreach (var property in value.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                throw Error(path + "." + property.Name, "is not an allowed property");
    }

    private static IReadOnlyDictionary<string, JsonElement> Metadata(JsonElement owner, params string[] known)
    {
        var metadata = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var extra in owner.EnumerateObject())
            if (!known.Contains(extra.Name, StringComparer.Ordinal))
                metadata.Add(extra.Name, extra.Value.Clone());

        return new ReadOnlyDictionary<string, JsonElement>(metadata);
    }

    private static JsonElement GetPropertyOrDefault(this JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) ? value : default;

    private static JsonException Error(string path, string problem) => new($"{path} {problem}.");

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[a-z][a-z0-9-]*\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex AgentIdPattern();
}
