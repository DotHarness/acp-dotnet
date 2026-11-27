using System.Text.Json;
using System.Threading.Channels;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.Transport;
using Xunit;

namespace DotHarness.Acp.Tests;

public sealed class RpcPeerTests
{
    [Fact]
    public async Task HandlesReverseRequestUsingSameIdWhilePromptIsPending()
    {
        using var deadline = NewDeadline();
        var ct = deadline.Token;
        var (local, foreign) = LoopbackTransport.Pair();
        await using var remote = foreign;
        await using var peer = new AcpConnection(local, new TestDispatcher
        {
            OnRequest = (method, parameters, _) =>
            {
                Assert.Equal("session/request_permission", method);
                Assert.Equal("s", parameters.GetProperty("sessionId").GetString());
                return ValueTask.FromResult(Json("""{"outcome":{"outcome":"cancelled"}}"""));
            }
        });

        var prompt = peer.RequestAsync("session/prompt", Json("""{"sessionId":"s","prompt":[]}"""), ct);
        var outbound = await remote.ReceiveAsync(ct);
        var id = outbound.GetProperty("id");
        Assert.Equal("session/prompt", outbound.GetProperty("method").GetString());

        await remote.SendAsync(new
        {
            jsonrpc = "2.0",
            id,
            method = "session/request_permission",
            @params = new { sessionId = "s" }
        }, ct);

        var permission = await remote.ReceiveAsync(ct);
        Assert.True(JsonElement.DeepEquals(id, permission.GetProperty("id")));
        Assert.Equal("cancelled", permission.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString());
        Assert.False(prompt.IsCompleted);

        await remote.SendAsync(new { jsonrpc = "2.0", id, result = new { stopReason = "end_turn" } }, ct);
        Assert.Equal("end_turn", (await prompt.WaitAsync(ct)).GetProperty("stopReason").GetString());
    }

    [Fact]
    public async Task OptInAdmissionPreservesMixedWireOrderWithoutAwaitingReplies()
    {
        using var deadline = NewDeadline();
        var ct = deadline.Token;
        var (local, foreign) = LoopbackTransport.Pair();
        await using var remote = foreign;
        var admitted = Channel.CreateUnbounded<(int Sequence, bool Request)>();
        var release = Signal();
        await using var peer = new AcpConnection(local, new TestDispatcher
        {
            OnRequest = async (_, parameters, token) =>
            {
                admitted.Writer.TryWrite((parameters.GetProperty("sequence").GetInt32(), true));
                await release.Task.WaitAsync(token);
                return Json("{}");
            },
            OnNotification = (_, parameters, _) =>
            {
                admitted.Writer.TryWrite((parameters.GetProperty("sequence").GetInt32(), false));
                return ValueTask.CompletedTask;
            }
        }, new AcpConnectionOptions { OrderHandlerAdmission = true });

        const int count = 128;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var payload = new { sequence = i, sessionId = "s" };
                if (i % 2 == 0)
                    await remote.SendAsync(new { jsonrpc = "2.0", id = i, method = "_probe", @params = payload }, ct);
                else
                    await remote.SendAsync(new { jsonrpc = "2.0", method = "_probe", @params = payload }, ct);
            }

            for (var i = 0; i < count; i++)
                Assert.Equal((i, i % 2 == 0), await admitted.Reader.ReadAsync(ct));
        }
        finally
        {
            release.TrySetResult();
        }

        var ids = Enumerable.Range(0, count).Where(i => i % 2 == 0).ToHashSet();
        while (ids.Count > 0)
            Assert.True(ids.Remove((await remote.ReceiveAsync(ct)).GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task FencedPromptWaitsForOrderedUpdatesWithoutBlockingAnotherSessionOrReply()
    {
        using var deadline = NewDeadline();
        var ct = deadline.Token;
        var firstStarted = Signal();
        var firstFinished = Signal();
        var secondStarted = Signal();
        var secondFinished = Signal();
        var otherFinished = Signal();
        var releaseFirst = Signal();
        var releaseSecond = Signal();
        var (local, foreign) = LoopbackTransport.Pair();
        await using var remote = foreign;
        await using var peer = new AcpConnection(local, new TestDispatcher
        {
            OnNotification = async (method, parameters, token) =>
            {
                Assert.Equal("session/update", method);
                if (parameters.GetProperty("sessionId").GetString() == "other")
                {
                    otherFinished.SetResult();
                    return;
                }

                if (parameters.GetProperty("sequence").GetInt32() == 1)
                {
                    firstStarted.SetResult();
                    await releaseFirst.Task.WaitAsync(token);
                    firstFinished.SetResult();
                }
                else
                {
                    Assert.True(firstFinished.Task.IsCompletedSuccessfully);
                    secondStarted.SetResult();
                    await releaseSecond.Task.WaitAsync(token);
                    secondFinished.SetResult();
                }
            }
        }, new AcpConnectionOptions { FenceV1PromptReplies = true });

        try
        {
            var prompt = peer.RequestAsync("session/prompt", Json("""{"sessionId":"main","prompt":[]}"""), ct);
            var outbound = await remote.ReceiveAsync(ct);
            var id = outbound.GetProperty("id");
            await UpdateAsync("main", 1);
            await firstStarted.Task.WaitAsync(ct);
            await UpdateAsync("main", 2);
            await UpdateAsync("other", 1);
            await otherFinished.Task.WaitAsync(ct);
            Assert.False(secondStarted.Task.IsCompleted);

            await remote.SendAsync(new { jsonrpc = "2.0", id, result = new { stopReason = "end_turn" } }, ct);
            var probe = peer.RequestAsync("_probe", Json("{}"), ct);
            var probeFrame = await remote.ReceiveAsync(ct);
            Assert.Equal("_probe", probeFrame.GetProperty("method").GetString());
            await remote.SendAsync(new { jsonrpc = "2.0", id = probeFrame.GetProperty("id"), result = new { ok = true } }, ct);
            Assert.True((await probe.WaitAsync(ct)).GetProperty("ok").GetBoolean());
            Assert.False(prompt.IsCompleted);

            releaseFirst.SetResult();
            await secondStarted.Task.WaitAsync(ct);
            Assert.False(prompt.IsCompleted);
            releaseSecond.SetResult();

            Assert.Equal("end_turn", (await prompt.WaitAsync(ct)).GetProperty("stopReason").GetString());
            Assert.True(secondFinished.Task.IsCompletedSuccessfully);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
        }

        ValueTask UpdateAsync(string sessionId, int sequence) => remote.SendAsync(new
        {
            jsonrpc = "2.0",
            method = "session/update",
            @params = new { sessionId, sequence }
        }, ct);
    }

    [Theory]
    [InlineData(AcpRequestCancellation.LocalWaitOnly)]
    [InlineData(AcpRequestCancellation.NotifyPeer)]
    public async Task CancellationDistinguishesLocalWaitAndRemoteHandlerAndKeepsTheConnectionUsable(
        AcpRequestCancellation mode)
    {
        using var deadline = NewDeadline();
        using var stopWaiting = new CancellationTokenSource();
        var ct = deadline.Token;
        var handlerStarted = Signal();
        var handlerCancelled = Signal();
        var release = Signal();
        var (left, right) = LoopbackTransport.Pair();
        await using var server = new AcpConnection(right, new TestDispatcher
        {
            OnRequest = async (method, _, token) =>
            {
                if (method == "_held")
                {
                    handlerStarted.SetResult();
                    try
                    {
                        await release.Task.WaitAsync(token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        handlerCancelled.SetResult();
                        throw;
                    }
                }
                else
                {
                    Assert.Equal("_probe", method);
                }

                return Json("""{"ok":true}""");
            }
        });
        await using var client = new AcpConnection(left, new TestDispatcher());

        try
        {
            var held = client.RequestAsync("_held", Json("{}"), mode, stopWaiting.Token);
            await handlerStarted.Task.WaitAsync(ct);
            stopWaiting.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held.WaitAsync(ct));
            Assert.False(ct.IsCancellationRequested);
            if (mode == AcpRequestCancellation.NotifyPeer)
                await handlerCancelled.Task.WaitAsync(ct);

            var result = await client.RequestAsync("_probe", Json("{}"), ct).WaitAsync(ct);
            Assert.True(result.GetProperty("ok").GetBoolean());
            Assert.Equal(mode == AcpRequestCancellation.NotifyPeer, handlerCancelled.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task EndOfInputReleasesPendingRequestsWithoutCallerCancellation()
    {
        using var deadline = NewDeadline();
        var ct = deadline.Token;
        var (local, foreign) = LoopbackTransport.Pair();
        await using var remote = foreign;
        await using var peer = new AcpConnection(local, new TestDispatcher());
        var pending = peer.RequestAsync("_unfinished", Json("{}"), CancellationToken.None);
        await remote.ReceiveAsync(ct);

        await remote.DisposeAsync();

        var error = await Record.ExceptionAsync(async () => await pending.WaitAsync(ct));
        Assert.NotNull(error);
        Assert.False(ct.IsCancellationRequested);
    }

    [Fact]
    public async Task RejectsBatchAsOneInvalidRequestWithoutDispatchingItsMembers()
    {
        using var deadline = NewDeadline();
        var ct = deadline.Token;
        var invoked = 0;
        var (local, foreign) = LoopbackTransport.Pair();
        await using var remote = foreign;
        await using var peer = new AcpConnection(local, new TestDispatcher
        {
            OnRequest = (_, _, _) =>
            {
                Interlocked.Increment(ref invoked);
                return ValueTask.FromResult(Json("{}"));
            }
        }, new AcpConnectionOptions { AllowNullRequestIds = false });

        await remote.SendAsync(Json("""[{"jsonrpc":"2.0","id":1,"method":"_in_batch","params":{}}]"""), ct);
        var invalid = await remote.ReceiveAsync(ct);
        Assert.Equal(JsonValueKind.Null, invalid.GetProperty("id").ValueKind);
        Assert.Equal(-32600, invalid.GetProperty("error").GetProperty("code").GetInt32());

        await remote.SendAsync(Json("""{"jsonrpc":"2.0","id":"next","method":"_valid","params":{}}"""), ct);
        var valid = await remote.ReceiveAsync(ct);
        Assert.Equal("next", valid.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Object, valid.GetProperty("result").ValueKind);
        Assert.Equal(1, Volatile.Read(ref invoked));
    }

    [Fact]
    public async Task RetainsRemoteErrorCodeAndData()
    {
        using var deadline = NewDeadline();
        var ct = deadline.Token;
        var (local, foreign) = LoopbackTransport.Pair();
        await using var remote = foreign;
        await using var peer = new AcpConnection(local, new TestDispatcher());
        var request = peer.RequestAsync("session/resume", Json("""{"sessionId":"gone"}"""), ct);
        var outbound = await remote.ReceiveAsync(ct);
        await remote.SendAsync(new
        {
            jsonrpc = "2.0",
            id = outbound.GetProperty("id"),
            error = new { code = -32002, message = "Unknown session", data = new { sessionId = "gone" } }
        }, ct);

        var error = await Assert.ThrowsAsync<AcpRpcException>(() => request.WaitAsync(ct));

        Assert.Equal(-32002, error.Code);
        Assert.Equal("gone", error.ErrorData?.GetProperty("sessionId").GetString());
    }

    private static CancellationTokenSource NewDeadline() => new(TimeSpan.FromSeconds(10));

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private sealed class TestDispatcher : IWireDispatcher
    {
        public Func<string, JsonElement, CancellationToken, ValueTask<JsonElement>>? OnRequest { get; init; }
        public Func<string, JsonElement, CancellationToken, ValueTask>? OnNotification { get; init; }

        public ValueTask<JsonElement> DispatchRequestAsync(string method, JsonElement parameters, CancellationToken ct) =>
            OnRequest is { } handle ? handle(method, parameters, ct) : throw new UnknownAcpMethodException(method);

        public ValueTask DispatchNotificationAsync(string method, JsonElement parameters, CancellationToken ct) =>
            OnNotification is { } handle ? handle(method, parameters, ct) : ValueTask.CompletedTask;
    }

    private sealed class LoopbackTransport(
        ChannelReader<ReadOnlyMemory<byte>> reader, ChannelWriter<ReadOnlyMemory<byte>> writer) : IAcpTransport
    {
        internal static (LoopbackTransport, LoopbackTransport) Pair()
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

        internal ValueTask SendAsync<T>(T message, CancellationToken ct) =>
            WriteMessageAsync(JsonSerializer.SerializeToUtf8Bytes(message), ct);

        internal async Task<JsonElement> ReceiveAsync(CancellationToken ct)
        {
            var frame = await ReadMessageAsync(ct) ?? throw new EndOfStreamException();
            return JsonSerializer.Deserialize<JsonElement>(frame.Span);
        }

        public ValueTask DisposeAsync()
        {
            writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
