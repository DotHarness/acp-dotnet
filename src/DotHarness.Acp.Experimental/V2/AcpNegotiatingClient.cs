using System.Text.Json;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using V1 = DotHarness.Acp.V1;

namespace DotHarness.Acp.V2;

/// <summary>A client that offers ACP v2 and can use a v1 agent on the same connection.</summary>
public sealed class AcpNegotiatingClient : IAsyncDisposable
{
    private readonly V2Endpoint _endpoint;

    public AcpNegotiatingClient(IAcpTransport transport, IAcpClientHandler v2Handler, V1.IAcpClientHandler v1Handler,
        IWireDispatcher? extension = null)
    {
        ArgumentNullException.ThrowIfNull(v2Handler);
        ArgumentNullException.ThrowIfNull(v1Handler);
        _endpoint = new V2Endpoint(transport, V2Endpoint.Profile.Base(new AcpClientDispatcher(v2Handler)),
            V2Endpoint.Profile.V1Base(new V1.AcpClientDispatcher(v1Handler)), isClient: true, extension);
        V2Agent = new AcpAgentCaller(_endpoint.CallerFor(2));
        V1Agent = new V1.AcpAgentCaller(_endpoint.CallerFor(1));
    }

    public AcpConnection Connection => _endpoint.Connection;

    public int? ProtocolVersion => _endpoint.ProtocolVersion;

    public AcpAgentCaller V2Agent { get; }

    public V1.AcpAgentCaller V1Agent { get; }

    public Task<AcpInitialization> InitializeAsync(InitializeRequest request, CancellationToken ct = default) =>
        InitializeWireAsync(AcpBindingJson.Write(request), ct);

    /// <summary>Retries initialization with v1 parameters before any other request.</summary>
    public Task<AcpInitialization> InitializeAsync(V1.InitializeRequest request, CancellationToken ct = default) =>
        InitializeWireAsync(V1.AcpBindingJson.Write(request), ct);

    private async Task<AcpInitialization> InitializeWireAsync(JsonElement request, CancellationToken ct)
    {
        var response = await _endpoint.InitializeClientAsync(request, ct).ConfigureAwait(false);
        return V2Endpoint.ReadVersion(response) == 1
            ? new AcpInitialization(V1.AcpBindingJson.Read<V1.InitializeResponse>(response))
            : new AcpInitialization(AcpBindingJson.Read<InitializeResponse>(response));
    }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}

public sealed class AcpInitialization
{
    internal AcpInitialization(V1.InitializeResponse response) => Version1 = response;

    internal AcpInitialization(InitializeResponse response) => Version2 = response;

    public int ProtocolVersion => Version1 is not null ? 1 : 2;

    public V1.InitializeResponse? Version1 { get; }

    public InitializeResponse? Version2 { get; }
}
