using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V1.Experimental;

public sealed class AcpV1ExperimentalClient : IAsyncDisposable
{
    public AcpV1ExperimentalClient(IAcpTransport transport, IAcpClientHandler handler, IWireDispatcher? extension = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var endpoint = new V1Endpoint(transport, new AcpClientDispatcher(handler), extension, isClient: true,
            createPolicy: V1ExperimentalCapabilityPolicy.FromInitialize);
        Connection = endpoint.Connection;
        Agent = new AcpAgentCaller(endpoint);
    }

    public AcpConnection Connection { get; }

    public AcpAgentCaller Agent { get; }

    public Task<InitializeResponse> InitializeAsync(InitializeRequest request, CancellationToken ct = default) =>
        Agent.InitializeAsync(request, ct);

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
