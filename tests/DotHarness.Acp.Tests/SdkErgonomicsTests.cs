using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using DotHarness.Acp.V1;
using V2 = DotHarness.Acp.V2;
using Xunit;

namespace DotHarness.Acp.Tests;

public sealed class SdkErgonomicsTests
{
    [Fact]
    public void SemanticUnionsAndFactoriesRoundTripWireJsonWithExtensionData()
    {
        var toolCall = new ToolCall
        {
            ToolCallId = new("call-1"),
            Title = "ReadFile",
            Kind = ToolKind.Read,
            Status = ToolCallStatus.InProgress,
            Content = new[] { ToolCallContent.FromText("hello") },
            ExtensionData = new Dictionary<string, JsonElement>
            {
                ["xTrace"] = Json("""{"seq":42}""")
            }
        };

        SessionUpdate update = toolCall;
        var json = JsonSerializer.Serialize(update, V1AcpJsonContext.Default.SessionUpdate);
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.Equal("tool_call", doc.RootElement.GetProperty("sessionUpdate").GetString());
            Assert.Equal("ReadFile", doc.RootElement.GetProperty("title").GetString());
            Assert.Equal(42, doc.RootElement.GetProperty("xTrace").GetProperty("seq").GetInt32());
        }

        var roundTripped = JsonSerializer.Deserialize(json, V1AcpJsonContext.Default.SessionUpdate);
        var arm = Assert.IsType<SessionUpdate.ToolCall>(roundTripped);
        Assert.Equal("ReadFile", arm.Value.Title);
        Assert.NotNull(arm.Value.ExtensionData);
        Assert.False(arm.Value.ExtensionData!.ContainsKey("sessionUpdate"));
        Assert.Equal(42, arm.Value.ExtensionData["xTrace"].GetProperty("seq").GetInt32());

        var cancelled = RequestPermissionOutcome.FromCancelled();
        var cancelledJson = JsonSerializer.Serialize(cancelled, V1AcpJsonContext.Default.RequestPermissionOutcome);
        Assert.Equal("""{"outcome":"cancelled"}""", cancelledJson);
        Assert.IsType<RequestPermissionOutcome.Cancelled>(
            JsonSerializer.Deserialize(cancelledJson, V1AcpJsonContext.Default.RequestPermissionOutcome));

        var agentChunk = SessionUpdate.FromAgentMessage("streaming");
        var chunkJson = JsonSerializer.Serialize(agentChunk, V1AcpJsonContext.Default.SessionUpdate);
        var parsedChunk = Assert.IsType<SessionUpdate.AgentMessageChunk>(
            JsonSerializer.Deserialize(chunkJson, V1AcpJsonContext.Default.SessionUpdate));
        var text = Assert.IsType<ContentBlock.Text>(parsedChunk.Value.Content);
        Assert.Equal("streaming", text.Value.Text);
    }

    [Fact]
    public void TaggedUnionsHonorConfiguredJsonMaxDepthAndReuseV2StateUpdate()
    {
        const int depth = 75;
        var deepJson = new string('[', depth) + "1" + new string(']', depth);
        var options = new JsonSerializerOptions
        {
            MaxDepth = 128,
            TypeInfoResolver = V1AcpJsonContext.Default
        };
        var contentBlockInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<ContentBlock>)options.GetTypeInfo(typeof(ContentBlock));
        using var deepDoc = JsonDocument.Parse(deepJson, new JsonDocumentOptions { MaxDepth = 128 });
        ContentBlock block = new TextContent
        {
            Text = "deep",
            ExtensionData = new Dictionary<string, JsonElement> { ["nested"] = deepDoc.RootElement.Clone() }
        };

        var serialized = JsonSerializer.Serialize(block, contentBlockInfo);
        var deserialized = Assert.IsType<ContentBlock.Text>(JsonSerializer.Deserialize(serialized, contentBlockInfo));
        Assert.Equal("deep", deserialized.Value.Text);

        V2.StateUpdate state = new V2.StateUpdate.Idle(new V2.IdleStateUpdate.EndTurn());
        V2.SessionUpdate v2Update = state;
        var stateJson = JsonSerializer.Serialize(v2Update, V2.V2AcpJsonContext.Default.SessionUpdate);
        var parsedState = Assert.IsType<V2.SessionUpdate.StateUpdate>(
            JsonSerializer.Deserialize(stateJson, V2.V2AcpJsonContext.Default.SessionUpdate));
        var idle = Assert.IsType<V2.StateUpdate.Idle>(parsedState.Value);
        Assert.IsType<V2.IdleStateUpdate.EndTurn>(idle.Value);
    }

    [Fact]
    public async Task HandlerFactoryReceivesPendingCompletionUntilConnectionCloses()
    {
        var (agentTransport, clientTransport) = ChannelTransport.Pair();
        Task? capturedDuringFactory = null;
        await using (var agent = new AcpV1Agent(agentTransport, (_, conn) =>
        {
            capturedDuringFactory = conn.Completion;
            Assert.False(conn.Completion.IsCompleted);
            return new MinimalAgent();
        }))
        {
            Assert.Same(capturedDuringFactory, agent.Connection.Completion);
            Assert.False(capturedDuringFactory!.IsCompleted);
            await clientTransport.DisposeAsync();
        }

        Assert.True(capturedDuringFactory!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task PreStartWriteFailureStillCompletesShutdownAndPreservesFault()
    {
        var failing = new FailingWriteTransport();
        await using var agent = new AcpV1Agent(failing, (_, conn) =>
        {
            Assert.Throws<IOException>(() => conn.NotifyAsync("_probe", Json("{}"), CancellationToken.None).GetAwaiter().GetResult());
            return new MinimalAgent();
        });

        var error = await Assert.ThrowsAsync<IOException>(() => agent.Connection.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Write failed before start.", error.Message);
        Assert.True(failing.Disposed);

        var preStartWriteFault = new FailingWriteTransport(failDispose: true);
        await using (var agentWithPreStartDispose = new AcpV1Agent(preStartWriteFault, (_, conn) =>
        {
            Assert.Throws<IOException>(() => conn.NotifyAsync("_probe", Json("{}"), CancellationToken.None).GetAwaiter().GetResult());
            conn.DisposeAsync().AsTask().GetAwaiter().GetResult();
            conn.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return new MinimalAgent();
        }))
        {
            var completionError = await Assert.ThrowsAsync<IOException>(() => agentWithPreStartDispose.Connection.Completion);
            Assert.Equal("Write failed before start.", completionError.Message);
        }

        var preStartDisposeFault = new FailingWriteTransport(failDispose: true);
        await using (var agentWithDisposeFault = new AcpV1Agent(preStartDisposeFault, (_, conn) =>
        {
            conn.DisposeAsync().AsTask().GetAwaiter().GetResult();
            conn.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return new MinimalAgent();
        }))
        {
            var disposeError = await Assert.ThrowsAsync<InvalidOperationException>(() => agentWithDisposeFault.Connection.Completion);
            Assert.Equal("Dispose failed.", disposeError.Message);
        }
    }

    [Fact]
    public async Task RequestContextScheduleAfterReplyRunsStrictlyAfterReplyAndSkipsErrors()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var (agentTransport, clientTransport) = ChannelTransport.Pair();
        var clientReceivedFrames = Channel.CreateUnbounded<string>();
        var observingClientTransport = new ObservingAcpTransport(
            clientTransport,
            onRead: bytes => clientReceivedFrames.Writer.TryWrite(Encoding.UTF8.GetString(bytes.Span)));

        await using var agent = new AcpV1Agent(agentTransport, client => new PostReplyAgent(client));
        await using var client = new AcpV1Client(observingClientTransport, new NoOpClient());

        await client.InitializeAsync(new InitializeRequest { ProtocolVersion = new(1) }, ct);
        _ = await clientReceivedFrames.Reader.ReadAsync(ct);

        var created = await client.Agent.SessionNewAsync(new NewSessionRequest
        {
            Cwd = Path.GetTempPath(),
            McpServers = []
        }, ct);
        Assert.Equal("s-after", created.SessionId.Value);

        var firstFrame = await clientReceivedFrames.Reader.ReadAsync(ct);
        var secondFrame = await clientReceivedFrames.Reader.ReadAsync(ct);

        using (var firstDoc = JsonDocument.Parse(firstFrame))
        {
            Assert.False(firstDoc.RootElement.TryGetProperty("method", out _));
            Assert.Equal("s-after", firstDoc.RootElement.GetProperty("result").GetProperty("sessionId").GetString());
        }

        using (var secondDoc = JsonDocument.Parse(secondFrame))
        {
            Assert.Equal("session/update", secondDoc.RootElement.GetProperty("method").GetString());
            var update = secondDoc.RootElement.GetProperty("params").GetProperty("update");
            Assert.Equal("available_commands_update", update.GetProperty("sessionUpdate").GetString());
        }

        await Assert.ThrowsAsync<AcpRpcException>(() => client.Agent.SessionLoadAsync(new LoadSessionRequest
        {
            SessionId = new("missing"),
            Cwd = Path.GetTempPath(),
            McpServers = []
        }, ct));

        var errorFrame = await clientReceivedFrames.Reader.ReadAsync(ct);
        using (var errDoc = JsonDocument.Parse(errorFrame))
            Assert.True(errDoc.RootElement.TryGetProperty("error", out _));

        await Task.Delay(50, ct);
        Assert.False(clientReceivedFrames.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ExtensionRouterAndTypedConnectionHelpersRoundTripCustomMethods()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var (agentTransport, clientTransport) = ChannelTransport.Pair();
        var notified = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var router = new AcpExtensionRouter()
            .OnRequest("_demo/echo", ExtensionJson.Default.DemoRequest, ExtensionJson.Default.DemoResponse,
                (req, _) => ValueTask.FromResult(new DemoResponse { Echoed = req.Message.ToUpperInvariant() }))
            .OnRequest("_demo/nullable", ExtensionJson.Default.DemoRequest, ExtensionJson.Default.DemoResponse,
                (_, _) => ValueTask.FromResult<DemoResponse>(null!))
            .OnNotification("_demo/ping", ExtensionJson.Default.DemoRequest, (req, _) =>
            {
                notified.TrySetResult(req.Message);
                return ValueTask.CompletedTask;
            })
            .OnFallbackRequest((method, _, _) => ValueTask.FromResult(Json($$"""{"fallback":"{{method}}"}""")));

        Assert.Throws<ArgumentException>(() => router.OnRequest("not_prefixed", (_, _) => ValueTask.FromResult(Json("{}"))));

        await using var agent = new AcpV1Agent(agentTransport, _ => new MinimalAgent(), extension: router);
        await using var client = new AcpV1Client(clientTransport, new NoOpClient());
        await client.InitializeAsync(new InitializeRequest { ProtocolVersion = new(1) }, ct);

        var echoed = await client.Connection.RequestAsync(
            "_demo/echo",
            new DemoRequest { Message = "hello" },
            ExtensionJson.Default.DemoRequest,
            ExtensionJson.Default.DemoResponse,
            ct: ct);
        Assert.Equal("HELLO", echoed.Echoed);

        var nullableReply = await client.Connection.RequestAsync(
            "_demo/nullable",
            new DemoRequest { Message = "empty" },
            ExtensionJson.Default.DemoRequest,
            ExtensionJson.Default.DemoResponse,
            ct: ct);
        Assert.Null(nullableReply);

        await client.Connection.NotifyAsync(
            "_demo/ping",
            new DemoRequest { Message = "pong" },
            ExtensionJson.Default.DemoRequest,
            ct);
        Assert.Equal("pong", await notified.Task.WaitAsync(ct));

        var fallback = await client.Connection.RequestAsync("_demo/other", Json("{}"), ct);
        Assert.Equal("_demo/other", fallback.GetProperty("fallback").GetString());
    }

    [Fact]
    public async Task ObservingTransportEnforcesWriteTimeoutAndPreservesInnerCancellation()
    {
        var writeCount = 0;
        await using var blocking = new BlockingWriteTransport();
        await using var observing = new ObservingAcpTransport(
            blocking,
            onWrite: _ => writeCount++,
            writeTimeout: TimeSpan.FromMilliseconds(40));

        var timeoutError = await Assert.ThrowsAsync<TimeoutException>(() =>
            observing.WriteMessageAsync("{}"u8.ToArray()).AsTask());
        Assert.IsType<TaskCanceledException>(timeoutError.InnerException);
        Assert.Equal(1, writeCount);

        await using var cancelling = new CancellingWriteTransport();
        await using var observingInnerCancel = new ObservingAcpTransport(
            cancelling,
            writeTimeout: TimeSpan.FromSeconds(30));

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            observingInnerCancel.WriteMessageAsync("{}"u8.ToArray()).AsTask());
    }

    private static JsonElement Json(string raw) => JsonSerializer.Deserialize<JsonElement>(raw);

    private sealed class NoOpClient : IAcpClientHandler;

    private sealed class MinimalAgent : IAcpAgentHandler
    {
        public ValueTask<InitializeResponse> InitializeAsync(InitializeRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(new InitializeResponse { ProtocolVersion = new(1) });
    }

    private sealed class PostReplyAgent(AcpClientCaller client) : IAcpAgentHandler
    {
        public ValueTask<InitializeResponse> InitializeAsync(InitializeRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(new InitializeResponse
            {
                ProtocolVersion = new(1),
                AgentCapabilities = new AgentCapabilities { LoadSession = true }
            });

        public ValueTask<NewSessionResponse> SessionNewAsync(NewSessionRequest parameters, CancellationToken ct)
        {
            var id = new SessionId("s-after");
            AcpRequestContext.ScheduleAfterReply(token => client.SessionUpdateAsync(new SessionNotification
            {
                SessionId = id,
                Update = SessionUpdate.FromAvailableCommands([new AvailableCommand { Name = "deploy", Description = "Deploy" }])
            }, token));
            return ValueTask.FromResult(new NewSessionResponse { SessionId = id });
        }

        public ValueTask<LoadSessionResponse> SessionLoadAsync(LoadSessionRequest parameters, CancellationToken ct)
        {
            AcpRequestContext.ScheduleAfterReply(token => client.SessionUpdateAsync(new SessionNotification
            {
                SessionId = parameters.SessionId,
                Update = SessionUpdate.FromAvailableCommands([new AvailableCommand { Name = "should_not_fire", Description = "" }])
            }, token));
            throw new AcpRpcException(-32002, "Session not found.");
        }
    }

    private sealed class FailingWriteTransport(bool failDispose = false) : IAcpTransport
    {
        public bool Disposed { get; private set; }

        public ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);

        public ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default) =>
            ValueTask.FromException(new IOException("Write failed before start."));

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return failDispose ? ValueTask.FromException(new InvalidOperationException("Dispose failed.")) : ValueTask.CompletedTask;
        }
    }

    private sealed class CancellingWriteTransport : IAcpTransport
    {
        public ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);

        public ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default) =>
            ValueTask.FromException(new OperationCanceledException("Inner transport cancelled."));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BlockingWriteTransport : IAcpTransport
    {
        public ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);

        public async ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default) =>
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ChannelTransport(
        ChannelReader<ReadOnlyMemory<byte>> reader,
        ChannelWriter<ReadOnlyMemory<byte>> writer) : IAcpTransport
    {
        public static (ChannelTransport Left, ChannelTransport Right) Pair()
        {
            var a = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
            var b = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
            return (new(a.Reader, b.Writer), new(b.Reader, a.Writer));
        }

        public async ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default)
        {
            while (await reader.WaitToReadAsync(ct))
                if (reader.TryRead(out var frame))
                    return frame;
            return null;
        }

        public ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default) =>
            writer.WriteAsync(message.ToArray(), ct);

        public ValueTask DisposeAsync()
        {
            writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class DemoRequest
{
    public required string Message { get; init; }
}

internal sealed class DemoResponse
{
    public required string Echoed { get; init; }
}

[JsonSerializable(typeof(DemoRequest))]
[JsonSerializable(typeof(DemoResponse))]
internal sealed partial class ExtensionJson : JsonSerializerContext;
