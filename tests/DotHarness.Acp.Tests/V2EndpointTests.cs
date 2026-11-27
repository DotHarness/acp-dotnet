using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using V1 = DotHarness.Acp.V1;
using V2 = DotHarness.Acp.V2;
using Extended = DotHarness.Acp.V2.Experimental;
using Xunit;

namespace DotHarness.Acp.Tests;

public sealed class V2EndpointTests
{
    [Fact]
    public async Task FailedRepeatKeepsSelectionAndFirstOtherRequestEndsTheHandshakeWindow()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        var (clientWire, agentWire) = Pair();
        var handler = new V2AgentHandler();
        await using var agent = new V2.AcpV2Agent(agentWire, handler);
        await using var client = new V2.AcpV2Client(clientWire, new V2ClientHandler());

        var before = await Assert.ThrowsAsync<AcpRpcException>(() =>
            client.Connection.RequestAsync("session/new", Json("""{"cwd":"C:\\workspace"}"""), ct));
        Assert.Equal(-32600, before.Code);
        Assert.Null(agent.ProtocolVersion);

        Assert.Equal("first", (await client.InitializeAsync(Init("first"), ct)).Info.Name);
        Assert.Equal("second", (await client.InitializeAsync(Init("second"), ct)).Info.Name);
        var rejected = await Assert.ThrowsAsync<AcpRpcException>(() => client.InitializeAsync(Init("reject"), ct));
        Assert.Equal(-32000, rejected.Code);
        Assert.Equal(2, agent.ProtocolVersion);

        var session = await client.Agent.SessionNewAsync(NewV2Session(), ct);
        Assert.Equal("v2-session", session.SessionId.Value);

        var repeated = await Assert.ThrowsAsync<AcpRpcException>(() =>
            client.Connection.RequestAsync("initialize", Json("""{"protocolVersion":2,"info":{"name":"late","version":"1"}}"""), ct));
        Assert.Equal(-32600, repeated.Code);
        Assert.Equal(3, handler.Initializations);
    }

    [Fact]
    public async Task UnnegotiatedAdditionalDirectoriesAreRejectedOnSendButIgnoredOnReceive()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        var (clientWire, agentWire) = Pair();
        var handler = new V2AgentHandler();
        await using var agent = new V2.AcpV2Agent(agentWire, handler);
        await using var client = new V2.AcpV2Client(clientWire, new V2ClientHandler());
        await client.InitializeAsync(Init("client"), ct);
        var path = Path.GetFullPath(Path.GetTempPath());
        var request = new V2.NewSessionRequest
        {
            Cwd = new(path),
            AdditionalDirectories = new([new V2.AbsolutePath(path)])
        };

        var rejected = await Assert.ThrowsAsync<AcpRpcException>(() => client.Agent.SessionNewAsync(request, ct));
        Assert.Equal(-32602, rejected.Code);
        Assert.Null(handler.LastNewSession);

        var result = await client.Connection.RequestAsync("session/new",
            JsonSerializer.SerializeToElement(request, V2.V2AcpJsonContext.Default.NewSessionRequest), ct);
        Assert.Equal("v2-session", result.GetProperty("sessionId").GetString());
        Assert.False(Assert.IsType<V2.NewSessionRequest>(handler.LastNewSession).AdditionalDirectories.HasValue);
    }

    [Fact]
    public async Task UnsupportedVersionsReturnStructuredErrorAndNewerInvalidOptionalParamsDoNotBlockDowngrade()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        var (clientWire, agentWire) = Pair();
        var handler = new V2AgentHandler();
        await using var agent = new V2.AcpV2Agent(agentWire, handler);
        await using var client = new V2.AcpV2Client(clientWire, new V2ClientHandler());

        var old = await Assert.ThrowsAsync<AcpRpcException>(() => client.Connection.RequestAsync("initialize",
            Json("""{"protocolVersion":1}"""), ct));

        Assert.Equal(-32022, old.Code);
        Assert.Equal(1, old.ErrorData!.Value.GetProperty("requested").GetInt32());
        Assert.Equal(2, Assert.Single(old.ErrorData.Value.GetProperty("supported").EnumerateArray()).GetInt32());
        Assert.Null(agent.ProtocolVersion);

        var result = await client.Connection.RequestAsync("initialize", Json("""
            {"protocolVersion":65535,"info":{"name":"future","version":"1"},"capabilities":42}
            """), ct);
        Assert.Equal(2, result.GetProperty("protocolVersion").GetInt32());
        Assert.Equal("future", result.GetProperty("info").GetProperty("name").GetString());
        Assert.Equal(2, agent.ProtocolVersion);
        var observed = JsonSerializer.SerializeToElement(handler.LastInitialization!, V2.V2AcpJsonContext.Default.InitializeRequest);
        if (observed.TryGetProperty("capabilities", out var capabilities))
            Assert.Empty(capabilities.EnumerateObject());
    }

    [Fact]
    public async Task MixedAgentUsesV1ShapeAndHandlerForARealV1Client()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        var (clientWire, agentWire) = Pair();
        var v2Handler = new V2AgentHandler();
        await using var agent = new V2.AcpV2Agent(agentWire, v2Handler, v1Fallback: new V1AgentHandler());
        await using var client = new V1.AcpV1Client(clientWire, new V1ClientHandler());

        var result = await client.InitializeAsync(new V1.InitializeRequest { ProtocolVersion = new(1) }, ct);

        Assert.Equal((ushort)1, result.ProtocolVersion.Value);
        Assert.Equal("legacy", result.AgentInfo.Value!.Name);
        Assert.Equal(1, agent.ProtocolVersion);
        Assert.Equal(0, v2Handler.Initializations);
        Assert.NotNull(agent.V1Client);
        var session = await client.Agent.SessionNewAsync(NewV1Session(), ct);
        Assert.Equal("v1-session", session.SessionId.Value);
    }

    [Fact]
    public async Task MixedClientCanUseAV1OnlyAgentWithoutCoercingTheV1ResponseToV2()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        var (clientWire, agentWire) = Pair();
        await using var agent = new V1.AcpV1Agent(agentWire, new V1AgentHandler());
        await using var client = new V2.AcpNegotiatingClient(clientWire, new V2ClientHandler(), new V1ClientHandler());

        var result = await client.InitializeAsync(Init("client"), ct);

        Assert.Equal(1, result.ProtocolVersion);
        Assert.Equal("legacy", result.Version1!.AgentInfo.Value!.Name);
        Assert.Null(result.Version2);

        var repeat = await Assert.ThrowsAsync<AcpRpcException>(() =>
            client.InitializeAsync(new V1.InitializeRequest { ProtocolVersion = new(1) }, ct));
        Assert.Equal(-32600, repeat.Code);
        Assert.Equal("v1-session", (await client.V1Agent.SessionNewAsync(NewV1Session(), ct)).SessionId.Value);
        await Assert.ThrowsAsync<AcpRpcException>(() => client.V2Agent.SessionNewAsync(NewV2Session(), ct));
    }

    [Fact]
    public async Task V2PromptReturnsInsertionBeforeCancelledIdleAndLeavesTheSessionUsable()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        var (clientWire, agentWire) = Pair();
        var handler = new V2AgentHandler();
        var replies = new V2ClientHandler();
        await using var agent = new V2.AcpV2Agent(agentWire, handler, v1Fallback: new V1AgentHandler());
        handler.Client = agent.Client;
        await using var client = new V2.AcpV2Client(clientWire, replies);
        await client.InitializeAsync(Init("client"), ct);
        var session = await client.Agent.SessionNewAsync(NewV2Session(), ct);
        var text = JsonSerializer.Deserialize("""{"type":"text","text":"Hello"}""", V2.V2AcpJsonContext.Default.ContentBlock)!;
        var prompt = new V2.PromptRequest { SessionId = session.SessionId, Prompt = [text] };

        var accepted = await client.Agent.SessionPromptAsync(prompt, ct);
        Assert.Equal("message-1", accepted.MessageId.Value);
        Assert.Equal(2, agent.ProtocolVersion);
        Assert.False(replies.Idle.Task.IsCompleted);

        await client.Agent.SessionCancelAsync(new V2.CancelSessionNotification { SessionId = session.SessionId }, ct);
        Assert.Equal("cancelled", await replies.Idle.Task.WaitAsync(ct));
        Assert.Equal("message-2", (await client.Agent.SessionPromptAsync(prompt, ct)).MessageId.Value);
    }

    [Fact]
    public async Task V2RejectsNullRequestIdsWithoutInitializingOrClosingTheConnection()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        var (clientWire, agentWire) = Pair();
        var handler = new V2AgentHandler();
        await using var wire = clientWire;
        await using var agent = new V2.AcpV2Agent(agentWire, handler, v1Fallback: new V1AgentHandler());

        await Write(wire, """{"jsonrpc":"2.0","id":null,"method":"initialize","params":{"protocolVersion":2,"info":{"name":"client","version":"1"}}}""", ct);
        using var invalid = JsonDocument.Parse((await wire.ReadMessageAsync(ct))!.Value);
        Assert.Equal(-32600, invalid.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, invalid.RootElement.GetProperty("id").ValueKind);
        Assert.Null(agent.ProtocolVersion);

        await Write(wire, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":2,"info":{"name":"client","version":"1"}}}""", ct);
        using var success = JsonDocument.Parse((await wire.ReadMessageAsync(ct))!.Value);
        Assert.Equal(2, success.RootElement.GetProperty("result").GetProperty("protocolVersion").GetInt32());
        Assert.Equal(1, handler.Initializations);
    }

    [Fact]
    public async Task ExperimentalProxyDispatchesBothSuccessorKinds()
    {
        using var timeout = Deadline();
        var ct = timeout.Token;
        var (clientWire, agentWire) = Pair();
        var handler = new ProxyHandler();
        await using var agent = new Extended.AcpV2ExperimentalProxy(agentWire, handler);
        await using var client = new Extended.AcpV2ExperimentalProxy(clientWire, new ProxyHandler());

        var result = await client.Proxy.ProxySuccessorAsync(
            new Extended.ProxySuccessorRequest { Method = "_inspect", Params = Json("""{"value":3}""") }, ct);
        await client.Proxy.ProxySuccessorNotificationAsync(
            new Extended.ProxySuccessorNotification { Method = "_changed" }, ct);

        Assert.Equal(3, result.Value.GetProperty("value").GetInt32());
        Assert.Equal("_changed", await handler.Notification.Task.WaitAsync(ct));
    }

    private static Task Write(IAcpTransport transport, string frame, CancellationToken ct) =>
        transport.WriteMessageAsync(Encoding.UTF8.GetBytes(frame), ct).AsTask();

    private static V2.InitializeRequest Init(string name) => new()
    {
        ProtocolVersion = new(2),
        Info = new V2.Implementation { Name = name, Version = "1" }
    };

    private static V1.NewSessionRequest NewV1Session() => new() { Cwd = Path.GetTempPath(), McpServers = [] };

    private static V2.NewSessionRequest NewV2Session() => new() { Cwd = new(Path.GetTempPath()) };

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(8));

    private sealed class V1ClientHandler : V1.IAcpClientHandler;

    private sealed class V1AgentHandler : V1.IAcpAgentHandler
    {
        public ValueTask<V1.InitializeResponse> InitializeAsync(V1.InitializeRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(new V1.InitializeResponse
            {
                ProtocolVersion = new(1),
                AgentInfo = new V1.Implementation { Name = "legacy", Version = "1" }
            });

        public ValueTask<V1.NewSessionResponse> SessionNewAsync(V1.NewSessionRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(new V1.NewSessionResponse { SessionId = new("v1-session") });
    }

    private sealed class V2AgentHandler : V2.IAcpAgentHandler
    {
        private int _prompts;

        public V2.AcpClientCaller? Client { get; set; }

        public V2.InitializeRequest? LastInitialization { get; private set; }

        public V2.NewSessionRequest? LastNewSession { get; private set; }

        public int Initializations { get; private set; }

        public ValueTask<V2.InitializeResponse> InitializeAsync(V2.InitializeRequest parameters, CancellationToken ct)
        {
            Initializations++;
            LastInitialization = parameters;
            if (parameters.Info.Name == "reject")
                throw new AcpRpcException(-32000, "Rejected.");
            return ValueTask.FromResult(new V2.InitializeResponse
            {
                ProtocolVersion = new(2),
                Info = parameters.Info,
                Capabilities = new V2.AgentCapabilities { Session = new V2.SessionCapabilities() }
            });
        }

        public ValueTask<V2.NewSessionResponse> SessionNewAsync(V2.NewSessionRequest parameters, CancellationToken ct)
        {
            LastNewSession = parameters;
            return ValueTask.FromResult(new V2.NewSessionResponse { SessionId = new("v2-session") });
        }

        public ValueTask<V2.PromptResponse> SessionPromptAsync(V2.PromptRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(new V2.PromptResponse
            {
                MessageId = new($"message-{Interlocked.Increment(ref _prompts)}")
            });

        public ValueTask SessionCancelAsync(V2.CancelSessionNotification parameters, CancellationToken ct)
        {
            var state = JsonSerializer.Deserialize(
                """{"sessionId":"v2-session","update":{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"}}""",
                V2.V2AcpJsonContext.Default.UpdateSessionNotification)!;
            return new(Client!.SessionUpdateAsync(state, ct));
        }
    }

    private sealed class V2ClientHandler : V2.IAcpClientHandler
    {
        public TaskCompletionSource<string> Idle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask SessionUpdateAsync(V2.UpdateSessionNotification parameters, CancellationToken ct)
        {
            var update = JsonSerializer.SerializeToElement(parameters, V2.V2AcpJsonContext.Default.UpdateSessionNotification)
                .GetProperty("update");
            if (update.TryGetProperty("state", out var state) && state.GetString() == "idle")
                Idle.TrySetResult(update.GetProperty("stopReason").GetString()!);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ProxyHandler : Extended.IAcpProxyHandler
    {
        public TaskCompletionSource<string> Notification { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<Extended.ProxySuccessorResponse> ProxySuccessorAsync(Extended.ProxySuccessorRequest parameters,
            CancellationToken ct) => ValueTask.FromResult(new Extended.ProxySuccessorResponse(parameters.Params.Value));

        public ValueTask ProxySuccessorNotificationAsync(Extended.ProxySuccessorNotification parameters, CancellationToken ct)
        {
            Notification.TrySetResult(parameters.Method);
            return ValueTask.CompletedTask;
        }
    }

    private static (IAcpTransport Client, IAcpTransport Agent) Pair()
    {
        var client = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        var agent = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        return (new Peer(client, agent), new Peer(agent, client));
    }

    private sealed class Peer(Channel<ReadOnlyMemory<byte>> input, Channel<ReadOnlyMemory<byte>> output) : IAcpTransport
    {
        public async ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default) =>
            await input.Reader.WaitToReadAsync(ct) ? await input.Reader.ReadAsync(ct) : null;

        public ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default) =>
            output.Writer.WriteAsync(message.ToArray(), ct);

        public ValueTask DisposeAsync()
        {
            output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
