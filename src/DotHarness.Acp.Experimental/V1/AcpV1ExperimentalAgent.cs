using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V1.Experimental;

public sealed class AcpV1ExperimentalAgent : IAsyncDisposable
{
    public AcpV1ExperimentalAgent(
        IAcpTransport transport,
        IAcpAgentHandler handler,
        IWireDispatcher? extension = null,
        AcpConnectionOptions? options = null)
        : this(transport, (_, _) => handler ?? throw new ArgumentNullException(nameof(handler)), extension, options)
    {
    }

    public AcpV1ExperimentalAgent(
        IAcpTransport transport,
        Func<AcpClientCaller, IAcpAgentHandler> handlerFactory,
        IWireDispatcher? extension = null,
        AcpConnectionOptions? options = null)
        : this(transport, (client, _) => (handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory)))(client),
            extension, options)
    {
    }

    public AcpV1ExperimentalAgent(
        IAcpTransport transport,
        Func<AcpClientCaller, AcpConnection, IAcpAgentHandler> handlerFactory,
        IWireDispatcher? extension = null,
        AcpConnectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(handlerFactory);
        AcpClientCaller? caller = null;
        var endpoint = new V1Endpoint(transport, (invoker, connection) =>
        {
            caller = new AcpClientCaller(invoker);
            var handler = handlerFactory(caller, connection)
                ?? throw new InvalidOperationException("The ACP agent handler factory returned null.");
            return new AcpAgentDispatcher(handler);
        }, extension, isClient: false, createPolicy: V1ExperimentalCapabilityPolicy.FromInitialize, options: options);
        Connection = endpoint.Connection;
        Client = caller!;
    }

    public AcpConnection Connection { get; }

    public AcpClientCaller Client { get; }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
