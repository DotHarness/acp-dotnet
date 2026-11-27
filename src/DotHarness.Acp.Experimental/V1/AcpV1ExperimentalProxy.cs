using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V1.Experimental;

/// <summary>Connects the distinct Proxy role. The handler performs chain initialization and forwarding.</summary>
public sealed class AcpV1ExperimentalProxy : IAsyncDisposable
{
    public AcpV1ExperimentalProxy(IAcpTransport transport, IAcpProxyHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Connection = new AcpConnection(transport, new AcpProxyDispatcher(handler));
        Proxy = new AcpProxyCaller(Connection);
    }

    public AcpConnection Connection { get; }

    public AcpProxyCaller Proxy { get; }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
