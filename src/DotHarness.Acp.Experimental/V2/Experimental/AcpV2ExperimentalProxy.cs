using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V2.Experimental;

/// <summary>Connects the Proxy role. The handler performs proxy-chain negotiation and forwarding.</summary>
public sealed class AcpV2ExperimentalProxy : IAsyncDisposable
{
    public AcpV2ExperimentalProxy(IAcpTransport transport, IAcpProxyHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        Connection = new AcpConnection(transport, new AcpProxyDispatcher(handler),
            new AcpConnectionOptions { AllowNullRequestIds = false });
        Proxy = new AcpProxyCaller(Connection);
    }

    public AcpConnection Connection { get; }

    public AcpProxyCaller Proxy { get; }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
