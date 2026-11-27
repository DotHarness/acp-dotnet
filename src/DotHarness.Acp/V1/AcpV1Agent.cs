using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V1;

public sealed class AcpV1Agent : IAsyncDisposable
{
    public AcpV1Agent(IAcpTransport transport, IAcpAgentHandler handler, IWireDispatcher? extension = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var endpoint = new V1Endpoint(transport, new AcpAgentDispatcher(handler), extension, isClient: false);
        Connection = endpoint.Connection;
        Client = new AcpClientCaller(endpoint);
    }

    public AcpConnection Connection { get; }

    public AcpClientCaller Client { get; }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
