using System.Threading.Channels;
using DotHarness.Acp.Transport;
using DotHarness.Acp.V1;
using Xunit;

namespace DotHarness.Acp.Tests;

public sealed class V1LifecycleTests
{
    [Fact]
    public async Task SessionCancelSettlesThePromptAndPreservesTheConnectionAndSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = timeout.Token;
        var fromClient = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        var fromAgent = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        var handler = new InterruptibleAgent();
        await using var agent = new AcpV1Agent(new LinkedTransport(fromClient, fromAgent), handler);
        await using var client = new AcpV1Client(new LinkedTransport(fromAgent, fromClient), new ClientHandler());
        await client.InitializeAsync(new InitializeRequest { ProtocolVersion = new(1) }, ct);
        var session = await client.Agent.SessionNewAsync(new NewSessionRequest
        {
            Cwd = Path.GetTempPath(),
            McpServers = []
        }, ct);
        var prompt = new PromptRequest { SessionId = session.SessionId, Prompt = [] };

        var active = client.Agent.SessionPromptAsync(prompt, ct);
        await handler.Started.Task.WaitAsync(ct);
        await client.Agent.SessionCancelAsync(new CancelNotification { SessionId = session.SessionId }, ct);

        Assert.Equal("cancelled", (await active).StopReason.Value);
        Assert.Equal(session.SessionId, await handler.Cancelled.Task.WaitAsync(ct));
        Assert.Equal("end_turn", (await client.Agent.SessionPromptAsync(prompt, ct)).StopReason.Value);
    }

    private sealed class ClientHandler : IAcpClientHandler;

    private sealed class InterruptibleAgent : IAcpAgentHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<SessionId> Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public ValueTask<InitializeResponse> InitializeAsync(InitializeRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(new InitializeResponse { ProtocolVersion = new(1) });

        public ValueTask<NewSessionResponse> SessionNewAsync(NewSessionRequest parameters, CancellationToken ct) =>
            ValueTask.FromResult(new NewSessionResponse { SessionId = new("session-1") });

        public async ValueTask<PromptResponse> SessionPromptAsync(PromptRequest parameters, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) != 1)
                return new() { StopReason = new("end_turn") };
            Started.TrySetResult();
            await Cancelled.Task.WaitAsync(ct);
            return new() { StopReason = new("cancelled") };
        }

        public ValueTask SessionCancelAsync(CancelNotification parameters, CancellationToken ct)
        {
            Cancelled.TrySetResult(parameters.SessionId);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class LinkedTransport(Channel<ReadOnlyMemory<byte>> input, Channel<ReadOnlyMemory<byte>> output) : IAcpTransport
    {
        public async ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default)
        {
            if (await input.Reader.WaitToReadAsync(ct))
                return await input.Reader.ReadAsync(ct);
            return null;
        }

        public ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default) =>
            output.Writer.WriteAsync(message.ToArray(), ct);

        public ValueTask DisposeAsync()
        {
            output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
