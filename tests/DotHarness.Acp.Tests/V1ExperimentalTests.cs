using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using DotHarness.Acp.V1.Experimental;
using Xunit;

namespace DotHarness.Acp.Tests;

public sealed class V1ExperimentalTests
{
    [Fact]
    public async Task ExperimentalPromptCarriesUsageAndBothMcpMessageKinds()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var (agentTransport, clientTransport) = await ConnectAsync(ct);
        var agentHandler = new AgentHandler
        {
            Capabilities = new AgentCapabilities
            {
                Providers = new ProvidersCapabilities(),
                Auth = new AgentAuthCapabilities { Status = new AuthStatusCapabilities() },
                McpCapabilities = new McpCapabilities { Acp = true }
            }
        };
        var provider = new ClientHandler();
        await using var agent = new AcpV1ExperimentalAgent(agentTransport, agentHandler);
        await using var client = new AcpV1ExperimentalClient(clientTransport, provider);
        provider.Notify = client.Agent.McpMessageAsync;
        agentHandler.CallMcp = agent.Client.McpMessageAsync;

        var opened = await client.InitializeAsync(new InitializeRequest
        {
            ProtocolVersion = (ushort)1,
            ExtensionData = new Dictionary<string, JsonElement> { ["_fixtureInit"] = Json("""{"step":1}""") }
        }, ct);
        Assert.Equal((ushort)1, opened.ProtocolVersion.Value);
        Assert.True(opened.AgentCapabilities.Value.McpCapabilities.Value.Acp.Value);
        Assert.Equal(1, agentHandler.InitialExtension.GetProperty("step").GetInt32());
        Assert.Equal(2, opened.ExtensionData!["_fixtureReply"].GetProperty("step").GetInt32());
        Assert.Empty((await client.Agent.ProvidersListAsync(new ListProvidersRequest(), ct)).Providers);
        await client.Agent.AuthStatusAsync(new AuthStatusRequest(), ct);

        var session = await client.Agent.SessionNewAsync(Read<NewSessionRequest>(
            """{"cwd":"/fixture","mcpServers":[{"type":"acp","name":"fixture","serverId":"mcp-s1"}]}"""), ct);
        var prompt = await client.Agent.SessionPromptAsync(new PromptRequest { SessionId = session.SessionId, Prompt = [] }, ct);

        Assert.NotNull(prompt.Usage.Value);
        Assert.Equal(31UL, prompt.Usage.Value.InputTokens);
        Assert.Equal(7UL, prompt.Usage.Value.OutputTokens);
        Assert.Equal("fixture/notify", (await agentHandler.Notification.Task.WaitAsync(ct)).Method);
        Assert.Equal("fixture/call", Assert.Single(provider.Requests));
    }

    [Fact]
    public async Task RejectsOnlyUnadvertisedExperimentalPathsBeforeHandlerDispatch()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var (agentTransport, clientTransport) = await ConnectAsync(ct);
        var handler = new AgentHandler
        {
            Capabilities = new AgentCapabilities
            {
                SessionCapabilities = new SessionCapabilities
                {
                    Fork = new Optional<SessionForkCapabilities?>(null),
                    Options = new SessionOptionsCapabilities()
                }
            }
        };
        await using var agent = new AcpV1ExperimentalAgent(agentTransport, handler);
        await using var client = new AcpV1ExperimentalClient(clientTransport, new ClientHandler());
        await client.InitializeAsync(new InitializeRequest { ProtocolVersion = (ushort)1 }, ct);

        const string fork = """{"sessionId":"s","cwd":"/fixture"}""";
        var rejected = await Assert.ThrowsAsync<AcpRpcException>(() => client.Agent.SessionForkAsync(Read<ForkSessionRequest>(fork), ct));
        Assert.Equal(-32601, rejected.Code);
        var inboundRejected = await Assert.ThrowsAsync<AcpRpcException>(() => client.Connection.RequestAsync("session/fork", Json(fork), ct));
        Assert.Equal(-32601, inboundRejected.Code);
        Assert.Equal(0, handler.Forks);

        var existingSession = Read<SessionOptionsRequest>("""{"cwd":"/fixture","sessionId":"s"}""");
        var badOptions = await Assert.ThrowsAsync<AcpRpcException>(() => client.Agent.SessionOptionsAsync(existingSession, ct));
        Assert.Equal(-32602, badOptions.Code);
        var advertisedOptions = await client.Agent.SessionOptionsAsync(Read<SessionOptionsRequest>("""{"cwd":"/fixture"}"""), ct);
        Assert.Empty(Assert.IsType<SessionConfigOption[]>(advertisedOptions.ConfigOptions.Value));

        var duplicateOptions = Read<NewSessionRequest>(
            """{"cwd":"/fixture","mcpServers":[],"configOptions":[{"configId":"mode","value":"first"},{"configId":"mode","value":"second"}]}""");
        var badInitialOptions = await Assert.ThrowsAsync<AcpRpcException>(() => client.Agent.SessionNewAsync(duplicateOptions, ct));
        Assert.Equal(-32602, badInitialOptions.Code);

        var unnegotiatedMcp = Read<NewSessionRequest>("""{"cwd":"/fixture","mcpServers":[{"type":"acp","name":"fixture","serverId":"m"}]}""");
        var badTransport = await Assert.ThrowsAsync<AcpRpcException>(() => client.Agent.SessionNewAsync(unnegotiatedMcp, ct));
        Assert.Equal(-32602, badTransport.Code);
        var noAuthStatus = await Assert.ThrowsAsync<AcpRpcException>(() => client.Agent.AuthStatusAsync(new AuthStatusRequest(), ct));
        Assert.Equal(-32601, noAuthStatus.Code);

        var proxyIsDistinct = await Assert.ThrowsAsync<AcpRpcException>(() =>
            client.Connection.RequestAsync("proxy/successor", Json("""{"method":"fixture/call"}"""), ct));
        Assert.Equal(-32601, proxyIsDistinct.Code);

        var informational = await client.Agent.SessionPromptAsync(Read<PromptRequest>("""{"sessionId":"s","prompt":[]}"""), ct);
        Assert.True(informational.Usage.HasValue);
    }

    [Fact]
    public async Task ProxyRoleSeparatelyDispatchesSuccessorRequestAndNotification()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var (left, right) = await ConnectAsync(ct);
        var proxy = new ProxyHandler();
        await using var caller = new AcpV1ExperimentalProxy(left, new ProxyHandler());
        await using var responder = new AcpV1ExperimentalProxy(right, proxy);

        var initialized = await caller.Proxy.ProxyInitializeAsync(
            new InitializeProxyRequest(new InitializeRequest { ProtocolVersion = (ushort)1 }), ct);
        Assert.Equal((ushort)1, initialized.Value.ProtocolVersion.Value);

        var payload = Json("""{"_meta":{"keep":[1,true,null]},"unmodeled":"opaque"}""");
        var request = new ProxySuccessorRequest { Method = "fixture/request", Params = payload };
        var result = await caller.Proxy.ProxySuccessorAsync(request, ct);
        Assert.True(JsonElement.DeepEquals(payload, result.Value));
        Assert.Equal("fixture/request", Assert.Single(proxy.RequestMethods));

        var notification = new ProxySuccessorNotification { Method = "fixture/notice", Params = payload };
        await caller.Proxy.ProxySuccessorNotificationAsync(notification, ct);
        var received = await proxy.Notification.Task.WaitAsync(ct);
        Assert.Equal("fixture/notice", received.Method);
        Assert.True(JsonElement.DeepEquals(payload, received.Params.Value));
    }

    private static T Read<T>(string value) =>
        JsonSerializer.Deserialize(value, (JsonTypeInfo<T>)V1ExperimentalAcpJsonContext.Default.GetTypeInfo(typeof(T))!)!;

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private static async Task<(StdioTransport Left, StdioTransport Right)> ConnectAsync(CancellationToken ct)
    {
        var name = "acp-v1-experimental-" + Guid.NewGuid().ToString("N");
        var left = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var right = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await Task.WhenAll(left.WaitForConnectionAsync(ct), right.ConnectAsync(ct));
            return (new StdioTransport(left, left), new StdioTransport(right, right));
        }
        catch
        {
            await left.DisposeAsync();
            await right.DisposeAsync();
            throw;
        }
    }

    private sealed class AgentHandler : IAcpAgentHandler
    {
        internal required AgentCapabilities Capabilities { get; init; }
        internal JsonElement InitialExtension { get; private set; }
        internal int Forks { get; private set; }
        internal TaskCompletionSource<MessageMcpNotification> Notification { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<MessageMcpRequest, CancellationToken, Task<MessageMcpResponse>>? CallMcp { get; set; }

        public ValueTask<InitializeResponse> InitializeAsync(InitializeRequest parameters, CancellationToken ct)
        {
            if (parameters.ExtensionData?.TryGetValue("_fixtureInit", out var extension) == true)
                InitialExtension = extension;
            return ValueTask.FromResult(new InitializeResponse
            {
                ProtocolVersion = (ushort)2,
                AgentCapabilities = Capabilities,
                ExtensionData = new Dictionary<string, JsonElement> { ["_fixtureReply"] = Json("""{"step":2}""") }
            });
        }

        public ValueTask<ListProvidersResponse> ProvidersListAsync(ListProvidersRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(new ListProvidersResponse { Providers = [] });

        public ValueTask<AuthStatusResponse> AuthStatusAsync(AuthStatusRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(Read<AuthStatusResponse>("""{"state":"unknown"}"""));

        public ValueTask<NewSessionResponse> SessionNewAsync(NewSessionRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(Read<NewSessionResponse>("""{"sessionId":"s"}"""));

        public ValueTask<ForkSessionResponse> SessionForkAsync(ForkSessionRequest parameters, CancellationToken ct)
        {
            Forks++;
            return ValueTask.FromResult(Read<ForkSessionResponse>("""{"sessionId":"forked"}"""));
        }

        public ValueTask<SessionOptionsResponse> SessionOptionsAsync(SessionOptionsRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(Read<SessionOptionsResponse>("""{"configOptions":[]}"""));

        public async ValueTask<PromptResponse> SessionPromptAsync(PromptRequest parameters, CancellationToken ct)
        {
            if (CallMcp is { } call)
            {
                var result = await call(Read<MessageMcpRequest>(
                    """{"serverId":"mcp-s1","requestId":"r1","method":"fixture/call","sessionId":"s","params":{"sample":3}}"""), ct);
                Assert.IsType<MessageMcpResponse.Case1>(result);
                await Notification.Task.WaitAsync(ct);
            }
            return Read<PromptResponse>(
                """{"stopReason":"end_turn","usage":{"inputTokens":31,"outputTokens":7,"totalTokens":38}}""");
        }

        public ValueTask McpMessageAsync(MessageMcpNotification parameters, CancellationToken ct)
        {
            Notification.TrySetResult(parameters);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ClientHandler : IAcpClientHandler
    {
        internal Func<MessageMcpNotification, CancellationToken, Task>? Notify { get; set; }
        internal List<string> Requests { get; } = [];

        public async ValueTask<MessageMcpResponse> McpMessageAsync(MessageMcpRequest parameters, CancellationToken ct)
        {
            Requests.Add(parameters.Method);
            await Notify!(new MessageMcpNotification
            {
                Method = "fixture/notify",
                RequestId = parameters.RequestId,
                ServerId = parameters.ServerId
            }, ct);
            return Read<MessageMcpResponse>("""{"result":{"hello":true}}""");
        }
    }

    private sealed class ProxyHandler : IAcpProxyHandler
    {
        internal List<string> RequestMethods { get; } = [];
        internal TaskCompletionSource<ProxySuccessorNotification> Notification { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<InitializeProxyResponse> ProxyInitializeAsync(InitializeProxyRequest request, CancellationToken ct) =>
            ValueTask.FromResult(new InitializeProxyResponse(new InitializeResponse { ProtocolVersion = request.Value.ProtocolVersion }));

        public ValueTask<ProxySuccessorResponse> ProxySuccessorAsync(ProxySuccessorRequest request, CancellationToken ct)
        {
            RequestMethods.Add(request.Method);
            return ValueTask.FromResult(new ProxySuccessorResponse(request.Params.Value));
        }

        public ValueTask ProxySuccessorNotificationAsync(ProxySuccessorNotification notification, CancellationToken ct)
        {
            Notification.TrySetResult(notification);
            return ValueTask.CompletedTask;
        }
    }
}
