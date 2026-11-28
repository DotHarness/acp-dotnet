using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V2.Experimental;

public sealed class AcpV2ExperimentalClient : IAsyncDisposable
{
    public AcpV2ExperimentalClient(
        IAcpTransport transport,
        IAcpClientHandler handler,
        IWireDispatcher? extension = null,
        AcpConnectionOptions? options = null)
        : this(transport, (_, _) => handler ?? throw new ArgumentNullException(nameof(handler)), extension, options)
    {
    }

    public AcpV2ExperimentalClient(
        IAcpTransport transport,
        Func<AcpAgentCaller, IAcpClientHandler> handlerFactory,
        IWireDispatcher? extension = null,
        AcpConnectionOptions? options = null)
        : this(transport, (agent, _) => (handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory)))(agent),
            extension, options)
    {
    }

    public AcpV2ExperimentalClient(
        IAcpTransport transport,
        Func<AcpAgentCaller, AcpConnection, IAcpClientHandler> handlerFactory,
        IWireDispatcher? extension = null,
        AcpConnectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(handlerFactory);
        AcpAgentCaller? agent = null;
        var endpoint = new V2Endpoint(transport, (ep, connection) =>
        {
            agent = new AcpAgentCaller(ep.CallerFor(2));
            var handler = handlerFactory(agent, connection)
                ?? throw new InvalidOperationException("The ACP client handler factory returned null.");
            return (V2Endpoint.Profile.ExtendedProfile(new AcpClientDispatcher(handler)), null);
        }, isClient: true, extension, options: options);
        Agent = agent!;
        Connection = endpoint.Connection;
    }

    public AcpConnection Connection { get; }

    public AcpAgentCaller Agent { get; }

    public Task<InitializeResponse> InitializeAsync(InitializeRequest request, CancellationToken ct = default) =>
        Agent.InitializeAsync(request, ct);

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
