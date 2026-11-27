using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using V1 = DotHarness.Acp.V1;

namespace DotHarness.Acp.V2.Experimental;

public sealed class AcpV2ExperimentalAgent : IAsyncDisposable
{
    private readonly V2Endpoint _endpoint;

    public AcpV2ExperimentalAgent(IAcpTransport transport, IAcpAgentHandler handler, IWireDispatcher? extension = null,
        V1.IAcpAgentHandler? v1Fallback = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _endpoint = new V2Endpoint(transport, V2Endpoint.Profile.ExtendedProfile(new AcpAgentDispatcher(handler)),
            v1Fallback is null ? null : V2Endpoint.Profile.V1Base(new V1.AcpAgentDispatcher(v1Fallback)),
            isClient: false, extension);
        Client = new AcpClientCaller(_endpoint.CallerFor(2));
        if (v1Fallback is not null)
            V1Client = new V1.AcpClientCaller(_endpoint.CallerFor(1));
    }

    public AcpConnection Connection => _endpoint.Connection;

    public int? ProtocolVersion => _endpoint.ProtocolVersion;

    public AcpClientCaller Client { get; }

    public V1.AcpClientCaller? V1Client { get; }

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}
