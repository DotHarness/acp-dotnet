using System.Buffers;
using System.Text.Json;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.V1;

internal sealed class V1Endpoint : IWireInvoker, IWireDispatcher
{
    private readonly IWireDispatcher _handler;
    private readonly IWireDispatcher? _extension;
    private readonly Func<JsonElement, JsonElement, V1CapabilityPolicy> _createPolicy;
    private readonly object _handshakeLock = new();
    private TaskCompletionSource<V1CapabilityPolicy?>? _handshake;
    private V1CapabilityPolicy? _capabilities;

    internal V1Endpoint(IAcpTransport transport, Func<IWireInvoker, AcpConnection, IWireDispatcher> createHandler,
        IWireDispatcher? extension, bool isClient, Func<JsonElement, JsonElement, V1CapabilityPolicy>? createPolicy = null,
        AcpConnectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(createHandler);
        _extension = extension;
        IsClient = isClient;
        _createPolicy = createPolicy ?? V1CapabilityPolicy.FromInitialize;
        Connection = new AcpConnection(transport, this, new AcpConnectionOptions
        {
            AllowNullRequestIds = true,
            FenceV1PromptReplies = IsClient || (options?.FenceV1PromptReplies ?? false),
            OrderHandlerAdmission = options?.OrderHandlerAdmission ?? false,
            NotificationError = options?.NotificationError
        }, autoStart: false);
        _handler = createHandler(this, Connection);
        Connection.Start();
    }

    internal AcpConnection Connection { get; }

    private bool IsClient { get; }

    public Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        if (IsClient && method == "initialize")
            return InitializeClientAsync(parameters, ct);

        GetCapabilities().EnsureAllowed(toAgent: IsClient, method, parameters);
        return Connection.RequestAsync(method, parameters, ct);
    }

    public Task NotifyAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        GetCapabilities().EnsureAllowed(toAgent: IsClient, method, parameters);
        return Connection.NotifyAsync(method, parameters, ct);
    }

    public async ValueTask<JsonElement> DispatchRequestAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        if (!IsClient && method == "initialize")
            return await InitializeAgentAsync(parameters, ct).ConfigureAwait(false);

        var capabilities = await GetIncomingCapabilitiesAsync(ct).ConfigureAwait(false) ?? throw NotInitialized();
        capabilities.EnsureAllowed(toAgent: !IsClient, method, parameters);
        return await ResolveHandler(method).DispatchRequestAsync(method, parameters, ct).ConfigureAwait(false);
    }

    public async ValueTask DispatchNotificationAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        var capabilities = await GetIncomingCapabilitiesAsync(ct).ConfigureAwait(false);
        if (capabilities is not null && capabilities.Allows(toAgent: !IsClient, method, parameters))
            await ResolveHandler(method).DispatchNotificationAsync(method, parameters, ct).ConfigureAwait(false);
    }

    private IWireDispatcher ResolveHandler(string method) =>
        method.StartsWith('_') && _extension is not null ? _extension : _handler;

    private async Task<JsonElement> InitializeClientAsync(JsonElement parameters, CancellationToken ct)
    {
        if (ReadProtocolVersion(parameters) != 1)
            throw new AcpRpcException(-32602, "This client supports only ACP protocol version 1.");

        var handshake = BeginHandshake();
        V1CapabilityPolicy? negotiated = null;
        var unsupportedVersion = false;
        try
        {
            var result = await Connection.RequestAsync("initialize", parameters, ct).ConfigureAwait(false);
            var version = ReadProtocolVersion(result);
            if (version != 1)
            {
                unsupportedVersion = true;
                throw new AcpRpcException(-32603, $"The agent selected unsupported ACP protocol version {version}.");
            }

            negotiated = _createPolicy(parameters, result);
            return result;
        }
        finally
        {
            FinishHandshake(handshake, negotiated);
            if (unsupportedVersion)
                await Connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<JsonElement> InitializeAgentAsync(JsonElement parameters, CancellationToken ct)
    {
        var handshake = BeginHandshake();
        V1CapabilityPolicy? negotiated = null;
        try
        {
            var result = await _handler.DispatchRequestAsync("initialize", parameters, ct).ConfigureAwait(false);
            if (ReadProtocolVersion(result) != 1)
                result = WithV1Version(result);

            negotiated = _createPolicy(parameters, result);
            return result;
        }
        finally
        {
            FinishHandshake(handshake, negotiated);
        }
    }

    private static ushort ReadProtocolVersion(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("protocolVersion", out var version)
        && version.ValueKind == JsonValueKind.Number
        && version.TryGetUInt16(out var value)
            ? value
            : throw new JsonException("ACP initialize requires a valid protocolVersion.");

    private static JsonElement WithV1Version(JsonElement result)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            foreach (var property in result.EnumerateObject())
            {
                if (property.NameEquals("protocolVersion"))
                    writer.WriteNumber("protocolVersion", 1);
                else
                    property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(bytes.WrittenMemory);
        return document.RootElement.Clone();
    }

    private TaskCompletionSource<V1CapabilityPolicy?> BeginHandshake()
    {
        lock (_handshakeLock)
        {
            if (_capabilities is not null)
                throw new AcpRpcException(-32600, "This ACP connection is already initialized.");
            if (_handshake is not null)
                throw new AcpRpcException(-32600, "ACP initialization is already in progress.");

            return _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void FinishHandshake(TaskCompletionSource<V1CapabilityPolicy?> handshake, V1CapabilityPolicy? negotiated)
    {
        lock (_handshakeLock)
        {
            Volatile.Write(ref _capabilities, negotiated);
            _handshake = null;
        }

        handshake.TrySetResult(negotiated);
    }

    private V1CapabilityPolicy GetCapabilities() => Volatile.Read(ref _capabilities) ?? throw NotInitialized();

    private ValueTask<V1CapabilityPolicy?> GetIncomingCapabilitiesAsync(CancellationToken ct)
    {
        var negotiated = Volatile.Read(ref _capabilities);
        if (negotiated is not null || !IsClient)
            return ValueTask.FromResult(negotiated);

        // A reverse call following the initialize reply can be dispatched before the client sees that reply.
        lock (_handshakeLock)
        {
            if (_capabilities is { } ready)
                return ValueTask.FromResult<V1CapabilityPolicy?>(ready);
            if (_handshake is { } pending)
                return new(pending.Task.WaitAsync(ct));
        }

        return ValueTask.FromResult<V1CapabilityPolicy?>(null);
    }

    private static AcpRpcException NotInitialized() => new(-32600, "ACP initialization must complete before this operation.");
}
