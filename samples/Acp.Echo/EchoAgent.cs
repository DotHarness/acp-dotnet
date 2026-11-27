using System.Collections.Concurrent;
using System.Text.Json;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.V1;

internal sealed class EchoAgent : IAcpAgentHandler
{
    private readonly ConcurrentDictionary<string, byte> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _prompts = new(StringComparer.Ordinal);

    public AcpClientCaller Client { get; set; } = null!;

    public ValueTask<InitializeResponse> InitializeAsync(InitializeRequest parameters, CancellationToken ct) =>
        ValueTask.FromResult(new InitializeResponse
        {
            ProtocolVersion = new(1),
            AgentInfo = new Implementation { Name = "acp-echo-agent", Version = "1" }
        });

    public ValueTask<NewSessionResponse> SessionNewAsync(NewSessionRequest parameters, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("n");
        _sessions.TryAdd(id, 0);
        return ValueTask.FromResult(new NewSessionResponse { SessionId = new(id) });
    }

    public async ValueTask<PromptResponse> SessionPromptAsync(PromptRequest parameters, CancellationToken ct)
    {
        var id = parameters.SessionId.Value;
        if (!_sessions.ContainsKey(id))
            throw new AcpRpcException(-32002, "Unknown session.", JsonSerializer.SerializeToElement(new { sessionId = id }));

        using var work = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_prompts.TryAdd(id, work))
            throw new AcpRpcException(-32600, "There is already a prompt running for this session.");

        try
        {
            var prompt = string.Concat(parameters.Prompt.OfType<ContentBlock.Case1>().Select(block => block.Value.Text));
            await Client.SessionUpdateAsync(new SessionNotification
            {
                SessionId = parameters.SessionId,
                Update = new SessionUpdate.Case2(new SessionUpdateCase2Payload { Content = Text(prompt) })
            }, work.Token);
            return new PromptResponse { StopReason = new(work.IsCancellationRequested ? "cancelled" : "end_turn") };
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            return new PromptResponse { StopReason = new("cancelled") };
        }
        finally
        {
            _prompts.TryRemove(id, out _);
        }
    }

    public async ValueTask SessionCancelAsync(CancelNotification parameters, CancellationToken ct)
    {
        if (_prompts.TryGetValue(parameters.SessionId.Value, out var work))
        {
            try { await work.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }
    }

    public static ContentBlock Text(string text) => new ContentBlock.Case1(new ContentBlockCase1Payload { Text = text });
}
