using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using V1 = DotHarness.Acp.V1;

namespace DotHarness.Acp.V2.Experimental;

public sealed class AcpV2ExperimentalAgent : IAsyncDisposable
{
    private readonly V2Endpoint _endpoint;

    public AcpV2ExperimentalAgent(
        IAcpTransport transport,
        IAcpAgentHandler handler,
        IWireDispatcher? extension = null,
        V1.IAcpAgentHandler? v1Fallback = null,
        AcpConnectionOptions? options = null)
        : this(transport, (_, _) => handler ?? throw new ArgumentNullException(nameof(handler)), extension, v1Fallback, options)
    {
    }

    public AcpV2ExperimentalAgent(
        IAcpTransport transport,
        Func<AcpClientCaller, IAcpAgentHandler> handlerFactory,
        IWireDispatcher? extension = null,
        V1.IAcpAgentHandler? v1Fallback = null,
        AcpConnectionOptions? options = null)
        : this(transport, (client, _) => (handlerFactory ?? throw new ArgumentNullException(nameof(handlerFactory)))(client),
            extension, v1Fallback, options)
    {
    }

    public AcpV2ExperimentalAgent(
        IAcpTransport transport,
        Func<AcpClientCaller, AcpConnection, IAcpAgentHandler> handlerFactory,
        IWireDispatcher? extension = null,
        V1.IAcpAgentHandler? v1Fallback = null,
        AcpConnectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(handlerFactory);
        AcpClientCaller? client = null;
        V1.AcpClientCaller? v1Client = null;
        _endpoint = new V2Endpoint(transport, (endpoint, connection) =>
        {
            client = new AcpClientCaller(endpoint.CallerFor(2));
            if (v1Fallback is not null)
                v1Client = new V1.AcpClientCaller(endpoint.CallerFor(1));
            var handler = handlerFactory(client, connection)
                ?? throw new InvalidOperationException("The ACP agent handler factory returned null.");
            return (V2Endpoint.Profile.ExtendedProfile(new AcpAgentDispatcher(handler)),
                v1Fallback is null ? null : V2Endpoint.Profile.V1Base(new V1.AcpAgentDispatcher(v1Fallback)));
        }, isClient: false, extension, allowV1Fallback: v1Fallback is not null, options);
        Client = client!;
        V1Client = v1Client;
    }

    public AcpConnection Connection => _endpoint.Connection;

    public int? ProtocolVersion => _endpoint.ProtocolVersion;

    public AcpClientCaller Client { get; }

    public V1.AcpClientCaller? V1Client { get; }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
