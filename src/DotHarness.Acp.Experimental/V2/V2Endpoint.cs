using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using V1 = DotHarness.Acp.V1;
using Extended = DotHarness.Acp.V2.Experimental;

namespace DotHarness.Acp.V2;

internal sealed class V2Endpoint : IWireDispatcher
{
    private readonly object _stateLock = new();
    private readonly Profile _v2;
    private readonly Profile? _v1;
    private readonly bool _isClient;
    private readonly IWireDispatcher? _extension;
    private Selection? _selection;
    private TaskCompletionSource<Selection?>? _initializing;
    private bool _otherRequest;

    internal V2Endpoint(IAcpTransport transport, Profile v2, Profile? v1, bool isClient,
        IWireDispatcher? extension, AcpConnectionOptions? options = null)
        : this(transport, (_, _) => (v2, v1), isClient, extension, allowV1Fallback: v1 is not null, options)
    {
    }

    internal V2Endpoint(IAcpTransport transport,
        Func<V2Endpoint, AcpConnection, (Profile V2, Profile? V1)> createProfiles,
        bool isClient, IWireDispatcher? extension, bool allowV1Fallback = false, AcpConnectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(createProfiles);
        _isClient = isClient;
        _extension = extension;
        Connection = new AcpConnection(transport, this, new AcpConnectionOptions
        {
            AllowNullRequestIds = allowV1Fallback || (options?.AllowNullRequestIds ?? false),
            OrderHandlerAdmission = options?.OrderHandlerAdmission ?? false,
            NotificationError = options?.NotificationError
        }, autoStart: false);
        (_v2, _v1) = createProfiles(this, Connection);
        Connection.Start();
    }

    internal AcpConnection Connection { get; }

    internal int? ProtocolVersion
    {
        get
        {
            lock (_stateLock)
                return _selection?.Profile.Version;
        }
    }

    internal IWireInvoker CallerFor(int version) => new VersionedCaller(this, version);

    internal async Task<JsonElement> InitializeClientAsync(JsonElement parameters, CancellationToken ct)
    {
        var requested = ReadVersion(parameters);
        var handshake = BeginInitialization(forClient: true, requested);
        Selection? selected = null;
        var invalidReply = false;
        try
        {
            var result = await Connection.RequestAsync("initialize", parameters, ct).ConfigureAwait(false);
            invalidReply = true;
            var responseVersion = ReadVersion(result);
            var profile = ProfileFor(responseVersion);
            if (profile is null || responseVersion > requested)
                throw new AcpRpcException(-32603, $"The agent selected unsupported ACP protocol version {responseVersion}.");

            JsonSerializer.Deserialize(result, profile.InitializeResponse);
            var effective = responseVersion < requested ? FilterNewerParameters(parameters, profile) : parameters;
            selected = Selection.Create(profile, effective, result);
            invalidReply = false;
            return result;
        }
        finally
        {
            FinishInitialization(handshake, selected);
            if (invalidReply)
                await Connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask<JsonElement> DispatchRequestAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        if (!_isClient && method == "initialize")
            return await InitializeAgentAsync(parameters, ct).ConfigureAwait(false);

        var selected = await GetIncomingSelectionAsync(request: true, ct).ConfigureAwait(false) ?? throw NotInitialized();
        if (!_isClient)
            parameters = selected.ApplyIncomingAgentRules(method, parameters);
        selected.EnsureAllowed(toAgent: !_isClient, method, parameters);
        return await Handler(selected, method).DispatchRequestAsync(method, parameters, ct).ConfigureAwait(false);
    }

    public async ValueTask DispatchNotificationAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        var selected = await GetIncomingSelectionAsync(request: false, ct).ConfigureAwait(false);
        if (selected is not null && selected.Allows(toAgent: !_isClient, method, parameters))
            await Handler(selected, method).DispatchNotificationAsync(method, parameters, ct).ConfigureAwait(false);
    }

    private async ValueTask<JsonElement> InitializeAgentAsync(JsonElement parameters, CancellationToken ct)
    {
        var requested = ReadVersion(parameters);
        var handshake = BeginInitialization(forClient: false, requested);
        Selection? selected = null;
        try
        {
            var profile = requested >= 2 ? _v2 : requested == 1 ? _v1 : null;
            if (profile is null)
                throw UnsupportedVersion(requested);
            var effective = requested > profile.Version ? FilterNewerParameters(parameters, profile) : parameters;
            var result = await profile.Handler.DispatchRequestAsync("initialize", effective, ct).ConfigureAwait(false);
            if (ReadVersion(result) != profile.Version)
                result = WithVersion(result, profile.Version);
            selected = Selection.Create(profile, effective, result);
            return result;
        }
        finally
        {
            FinishInitialization(handshake, selected);
        }
    }

    private TaskCompletionSource<Selection?> BeginInitialization(bool forClient, int requested)
    {
        lock (_stateLock)
        {
            if (_otherRequest || _initializing is not null)
                throw new AcpRpcException(-32600, "ACP initialize can only be sent before the first other request and must not overlap.");

            if (forClient && (ProfileFor(requested) is null || (_selection is null && requested != 2)))
                throw new AcpRpcException(-32602, "The initial ACP request must offer protocol version 2.");

            return _initializing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void FinishInitialization(TaskCompletionSource<Selection?> handshake, Selection? selected)
    {
        Selection? effective;
        lock (_stateLock)
        {
            if (selected is not null)
            {
                Connection.UseProtocolVersion(selected.Profile.Version,
                    fenceV1PromptReplies: _isClient && selected.Profile.Version == 1);
                _selection = selected;
            }
            effective = _selection;
            _initializing = null;
        }
        handshake.TrySetResult(effective);
    }

    private ValueTask<Selection?> GetIncomingSelectionAsync(bool request, CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (!_isClient && request && _selection is not null)
            {
                _otherRequest = true;
                if (_initializing is not null)
                    return ValueTask.FromResult<Selection?>(null);
            }

            if (_selection is { } selected)
                return ValueTask.FromResult<Selection?>(selected);
            if (_isClient && _initializing is { } handshake)
                return new(handshake.Task.WaitAsync(ct));

            return ValueTask.FromResult<Selection?>(null);
        }
    }

    private void GuardOutgoing(int version, string method, JsonElement parameters, bool request)
    {
        lock (_stateLock)
        {
            if (_isClient && _initializing is not null)
                throw new AcpRpcException(-32600, "Wait for ACP initialize before sending another message.");
            var selected = _selection ?? throw NotInitialized();
            if (selected.Profile.Version != version)
                throw new AcpRpcException(-32600, $"This connection negotiated ACP version {selected.Profile.Version}, not {version}.");

            selected.EnsureAllowed(toAgent: _isClient, method, parameters);
            if (_isClient && request)
                _otherRequest = true;
        }
    }

    private Profile? ProfileFor(int version) => version switch
    {
        1 => _v1,
        2 => _v2,
        _ => null
    };

    private IWireDispatcher Handler(Selection selected, string method) =>
        method.StartsWith('_') && _extension is not null ? _extension : selected.Profile.Handler;

    internal static ushort ReadVersion(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("protocolVersion", out var version)
        && version.ValueKind == JsonValueKind.Number
        && version.TryGetUInt16(out var number)
            ? number
            : throw new JsonException("ACP initialize requires a protocolVersion integer from 0 to 65535.");

    private AcpRpcException UnsupportedVersion(int requested) => new(
        -32022, "Unsupported protocol version.", WriteObject(writer =>
        {
            writer.WriteNumber("requested", requested);
            writer.WriteStartArray("supported");
            if (_v1 is not null)
                writer.WriteNumberValue(1);
            writer.WriteNumberValue(2);
            writer.WriteEndArray();
        }));

    private static AcpRpcException NotInitialized() => new(-32600, "ACP initialization must complete before this operation.");

    private static JsonElement WithVersion(JsonElement result, int version) => WriteObject(writer =>
    {
        foreach (var field in result.EnumerateObject())
        {
            if (field.NameEquals("protocolVersion"))
                writer.WriteNumber("protocolVersion", version);
            else
                field.WriteTo(writer);
        }
    });

    private static JsonElement FilterNewerParameters(JsonElement parameters, Profile profile)
    {
        var required = parameters.EnumerateObject()
            .Where(p => p.NameEquals("protocolVersion") || (profile.Version == 2 && p.NameEquals("info")))
            .ToArray();
        var accepted = new List<JsonProperty>(required);
        foreach (var field in parameters.EnumerateObject())
        {
            if (field.NameEquals("protocolVersion") || (profile.Version == 2 && field.NameEquals("info")))
                continue;
            try
            {
                JsonSerializer.Deserialize(WriteObject(writer =>
                {
                    foreach (var part in required)
                        part.WriteTo(writer);
                    field.WriteTo(writer);
                }), profile.InitializeRequest);
                accepted.Add(field);
            }
            catch (JsonException)
            {
                // The field is not understood in the selected version.
            }
        }

        return WriteObject(writer =>
        {
            foreach (var field in accepted)
                field.WriteTo(writer);
        });
    }

    private static JsonElement WriteObject(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    internal sealed record Profile(int Version, bool Experimental, IWireDispatcher Handler,
        JsonTypeInfo InitializeRequest, JsonTypeInfo InitializeResponse)
    {
        internal static Profile Base(IWireDispatcher handler) => new(2, false, handler,
            V2AcpJsonContext.Default.InitializeRequest, V2AcpJsonContext.Default.InitializeResponse);

        internal static Profile ExtendedProfile(IWireDispatcher handler) => new(2, true, handler,
            Extended.V2ExperimentalAcpJsonContext.Default.InitializeRequest,
            Extended.V2ExperimentalAcpJsonContext.Default.InitializeResponse);

        internal static Profile V1Base(IWireDispatcher handler) => new(1, false, handler,
            V1.V1AcpJsonContext.Default.InitializeRequest, V1.V1AcpJsonContext.Default.InitializeResponse);
    }

    private sealed class Selection(Profile profile, V1.V1CapabilityPolicy? v1, V2CapabilityPolicy? v2)
    {
        internal Profile Profile { get; } = profile;

        internal static Selection Create(Profile profile, JsonElement parameters, JsonElement result) =>
            profile.Version == 1
                ? new(profile, V1.V1CapabilityPolicy.FromInitialize(parameters, result), null)
                : new(profile, null, V2CapabilityPolicy.FromInitialize(parameters, result, profile.Experimental));

        internal void EnsureAllowed(bool toAgent, string method, JsonElement parameters)
        {
            if (v1 is not null)
                v1.EnsureAllowed(toAgent, method, parameters);
            else
                v2!.EnsureAllowed(toAgent, method, parameters);
        }

        internal JsonElement ApplyIncomingAgentRules(string method, JsonElement parameters) =>
            v2?.ApplyIncomingAgentRules(method, parameters) ?? parameters;

        internal bool Allows(bool toAgent, string method, JsonElement parameters) =>
            v1?.Allows(toAgent, method, parameters) ?? v2!.Allows(toAgent, method, parameters);
    }

    private sealed class VersionedCaller(V2Endpoint owner, int version) : IWireInvoker
    {
        public Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken ct)
        {
            if (method == "initialize" && owner._isClient)
            {
                if (owner._v1 is not null)
                    throw new AcpRpcException(-32600, "Use AcpNegotiatingClient.InitializeAsync to select the protocol version.");
                return owner.InitializeClientAsync(parameters, ct);
            }

            owner.GuardOutgoing(version, method, parameters, request: true);
            return owner.Connection.RequestAsync(method, parameters, ct);
        }

        public Task NotifyAsync(string method, JsonElement parameters, CancellationToken ct)
        {
            owner.GuardOutgoing(version, method, parameters, request: false);
            return owner.Connection.NotifyAsync(method, parameters, ct);
        }
    }
}
