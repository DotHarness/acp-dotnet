namespace DotHarness.Acp.Registry;

public sealed class RegistryClient(HttpClient httpClient)
{
    public static Uri DefaultIndexUri { get; } =
        new("https://cdn.agentclientprotocol.com/registry/v1/latest/registry.json");

    public Task<RegistryIndex> GetIndexAsync(CancellationToken ct = default) =>
        GetIndexAsync(DefaultIndexUri, RegistryIndexFormat.PublishedStable, ct);

    public async Task<RegistryIndex> GetIndexAsync(
        Uri address, RegistryIndexFormat format = RegistryIndexFormat.PublishedStable, CancellationToken ct = default)
    {
        RegistryReader.ValidateFormat(format);
        using var response = await httpClient.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await RegistryReader.ReadIndexAsync(content, format, ct).ConfigureAwait(false);
    }

    public async Task<RegistryAgent> GetAgentAsync(Uri address, CancellationToken ct = default)
    {
        using var response = await httpClient.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await RegistryReader.ReadAgentAsync(content, ct).ConfigureAwait(false);
    }
}
