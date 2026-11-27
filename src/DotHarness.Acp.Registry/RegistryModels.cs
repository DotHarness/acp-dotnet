using System.Text.Json;

namespace DotHarness.Acp.Registry;

public enum RegistryIndexFormat
{
    Schema,
    PublishedStable,
    PublishedPreview
}

public enum RegistryReleaseChannel
{
    Stable,
    Preview
}

public enum RegistryPlatform
{
    MacOSArm64,
    MacOSX64,
    LinuxArm64,
    LinuxArm64Musl,
    LinuxX64,
    LinuxX64Musl,
    WindowsArm64,
    WindowsX64
}

public sealed record RegistryIndex(
    string Version,
    IReadOnlyList<RegistryAgent> Agents,
    IReadOnlyDictionary<string, JsonElement> Metadata)
{
    public RegistryAgent? FindAgent(string id) =>
        Agents.FirstOrDefault(agent => string.Equals(agent.Id, id, StringComparison.Ordinal));
}

public sealed record RegistryAgent
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required RegistryRelease Release { get; init; }
    public RegistryRelease? Preview { get; init; }
    public Uri? Repository { get; init; }
    public Uri? Website { get; init; }
    public required IReadOnlyList<string> Authors { get; init; }
    public string? License { get; init; }
    public Uri? LicenseUrl { get; init; }
    public string? Icon { get; init; }
    public required IReadOnlyDictionary<string, JsonElement> Metadata { get; init; }

    public RegistryRelease? SelectRelease(RegistryReleaseChannel channel) => channel switch
    {
        RegistryReleaseChannel.Stable => Release.IsPrerelease ? null : Release,
        RegistryReleaseChannel.Preview =>
            Preview is { } preview && RegistryVersions.Compare(preview.Version, Release.Version) > 0
                ? preview : Release,
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };
}

public sealed record RegistryRelease
{
    internal RegistryRelease(string version, RegistryDistribution distribution)
    {
        Version = version;
        Distribution = distribution;
    }

    public string Version { get; }
    public RegistryDistribution Distribution { get; }
    public bool IsPrerelease => Version.Contains("-preview.", StringComparison.Ordinal);
}

public sealed record RegistryDistribution(
    IReadOnlyDictionary<RegistryPlatform, RegistryBinaryTarget> BinaryTargets,
    RegistryPackageTarget? Npx,
    RegistryPackageTarget? Uvx)
{
    public RegistryBinaryTarget? FindBinary(RegistryPlatform platform) =>
        BinaryTargets.TryGetValue(platform, out var target) ? target : null;
}

public sealed record RegistryBinaryTarget(
    Uri Archive,
    string Command,
    string? Sha256,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment);

public sealed record RegistryPackageTarget(
    string Package,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment);
