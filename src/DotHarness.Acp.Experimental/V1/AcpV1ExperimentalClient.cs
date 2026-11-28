using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V1.Experimental;

public sealed class AcpV1ExperimentalClient : IAsyncDisposable
{
    public AcpV1ExperimentalClient(
        IAcpTransport transport,
        IAcpClientHandler handler,
        IWireDispatcher? extension = null,
        AcpConnectionOptions? options = null)
        : this(transport, (_, _) => handler ?? throw new ArgumentNullException(nameof(handler)), extension, options)
    {
    }

    public AcpV1ExperimentalClient(
        IAcpTransport transport,
        Func<AcpAgentCaller, IAcpClientHandler> handlerFactory,
        IWireDispatcher? extension = null,
        AcpConnectionOptions? options = null)
        : this(transport, (agent, _) => (handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory)))(agent),
            extension, options)
    {
    }

    public AcpV1ExperimentalClient(
        IAcpTransport transport,
        Func<AcpAgentCaller, AcpConnection, IAcpClientHandler> handlerFactory,
        IWireDispatcher? extension = null,
        AcpConnectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(handlerFactory);
        AcpAgentCaller? caller = null;
        var endpoint = new V1Endpoint(transport, (invoker, connection) =>
        {
            caller = new AcpAgentCaller(invoker);
            var handler = handlerFactory(caller, connection)
                ?? throw new InvalidOperationException("The ACP client handler factory returned null.");
            return new AcpClientDispatcher(handler);
        }, extension, isClient: true, createPolicy: V1ExperimentalCapabilityPolicy.FromInitialize, options: options);
        Connection = endpoint.Connection;
        Agent = caller!;
    }

    public AcpConnection Connection { get; }

    public AcpAgentCaller Agent { get; }

    public Task<InitializeResponse> InitializeAsync(InitializeRequest request, CancellationToken ct = default) =>
        Agent.InitializeAsync(request, ct);

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
