using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using DotHarness.Acp.V1;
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
    public async Task ObservingTransportEnforcesWriteTimeout()
    {
        var writeCount = 0;
        await using var blocking = new BlockingWriteTransport();
        await using var observing = new ObservingAcpTransport(
            blocking,
            onWrite: _ => writeCount++,
            writeTimeout: TimeSpan.FromMilliseconds(40));

        await Assert.ThrowsAsync<TimeoutException>(() =>
            observing.WriteMessageAsync("{}"u8.ToArray()).AsTask());
        Assert.Equal(1, writeCount);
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
