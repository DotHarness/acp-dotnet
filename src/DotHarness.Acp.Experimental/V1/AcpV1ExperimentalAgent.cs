using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V1.Experimental;

public sealed class AcpV1ExperimentalAgent : IAsyncDisposable
{
    public AcpV1ExperimentalAgent(IAcpTransport transport, IAcpAgentHandler handler, IWireDispatcher? extension = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var endpoint = new V1Endpoint(transport, new AcpAgentDispatcher(handler), extension, isClient: false,
            createPolicy: V1ExperimentalCapabilityPolicy.FromInitialize);
        Connection = endpoint.Connection;
        Client = new AcpClientCaller(endpoint);
    }

    public AcpConnection Connection { get; }

    public AcpClientCaller Client { get; }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
