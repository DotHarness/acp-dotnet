using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V2.Experimental;

public sealed class AcpV2ExperimentalClient : IAsyncDisposable
{
    public AcpV2ExperimentalClient(IAcpTransport transport, IAcpClientHandler handler, IWireDispatcher? extension = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var endpoint = new V2Endpoint(transport, V2Endpoint.Profile.ExtendedProfile(new AcpClientDispatcher(handler)),
            v1: null, isClient: true, extension);
        Agent = new AcpAgentCaller(endpoint.CallerFor(2));
        Connection = endpoint.Connection;
    }

    public AcpConnection Connection { get; }

    public AcpAgentCaller Agent { get; }

    public Task<InitializeResponse> InitializeAsync(InitializeRequest request, CancellationToken ct = default) =>
        Agent.InitializeAsync(request, ct);

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
