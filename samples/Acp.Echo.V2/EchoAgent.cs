using System.Collections.Concurrent;
using System.Text.Json;
using DotHarness.Acp.Rpc;
using DotHarness.Acp.V2;

internal sealed class EchoAgent(AcpClientCaller client) : IAcpAgentHandler
{
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    public ValueTask<InitializeResponse> InitializeAsync(InitializeRequest parameters, CancellationToken ct) =>
        ValueTask.FromResult(new InitializeResponse
        {
            ProtocolVersion = new(2),
            Info = new Implementation { Name = "acp-echo-agent-v2", Version = "1" },
            Capabilities = new AgentCapabilities { Session = new SessionCapabilities() }
        });

    public ValueTask<NewSessionResponse> SessionNewAsync(NewSessionRequest parameters, CancellationToken ct)
    {
        RequireAbsolute(parameters.Cwd);
        var id = Guid.NewGuid().ToString("n");
        _sessions.TryAdd(id, new Session(parameters.Cwd));
        return ValueTask.FromResult(new NewSessionResponse { SessionId = new(id) });
    }

    public ValueTask<ListSessionsResponse> SessionListAsync(ListSessionsRequest parameters, CancellationToken ct)
    {
        if (parameters.Cursor.GetValueOrDefault() is { Value.Length: > 0 })
            throw new AcpRpcException(-32602, "Unknown cursor.");

        var cwd = parameters.Cwd.GetValueOrDefault();
        if (cwd is { } directory)
            RequireAbsolute(directory);

        return ValueTask.FromResult(new ListSessionsResponse
        {
            Sessions = _sessions.Where(entry => cwd is null || entry.Value.Cwd == cwd)
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => new SessionInfo { SessionId = new(entry.Key), Cwd = entry.Value.Cwd }).ToArray()
        });
    }

    public async ValueTask<ResumeSessionResponse> SessionResumeAsync(ResumeSessionRequest parameters, CancellationToken ct)
    {
        RequireAbsolute(parameters.Cwd);
        var session = GetSession(parameters.SessionId);
        if (session.Cwd != parameters.Cwd)
            throw new AcpRpcException(-32602, "The session has a different working directory.");

        var replay = parameters.ReplayFrom.GetValueOrDefault();
        if (replay is not null && replay is not ReplayFrom.Start)
            throw new AcpRpcException(-32602, "This sample only supports replay from the start.");

        lock (session)
            session.Active = true;
        if (replay is not null)
        {
            foreach (var update in session.History.ToArray())
                await client.SessionUpdateAsync(update, ct);
            await client.SessionUpdateAsync(new UpdateSessionNotification
            {
                SessionId = parameters.SessionId,
                Update = new SessionUpdate.ReplayComplete()
            }, ct);
        }

        string state;
        lock (session)
            state = session.Work is null ? "idle" : "running";
        await client.SessionUpdateAsync(new UpdateSessionNotification
        {
            SessionId = parameters.SessionId,
            Update = new SessionInfoUpdate { Title = "Echo session" }
        }, ct);
        await SendAsync(parameters.SessionId, new { sessionUpdate = "state_update", state }, ct);
        return new ResumeSessionResponse();
    }

    public async ValueTask<CloseSessionResponse> SessionCloseAsync(CloseSessionRequest parameters, CancellationToken ct)
    {
        if (_sessions.TryGetValue(parameters.SessionId.Value, out var session))
        {
            lock (session)
            {
                session.Active = false;
                session.Work?.Cancel();
            }
            await session.Turns.WaitAsync(ct);
            session.Turns.Release();
        }
        return new CloseSessionResponse();
    }

    public async ValueTask<PromptResponse> SessionPromptAsync(PromptRequest parameters, CancellationToken ct)
    {
        var session = GetSession(parameters.SessionId);
        var key = parameters.IdempotencyKey.HasValue ? parameters.IdempotencyKey.Value?.Value : null;
        await session.Turns.WaitAsync(ct);
        CancellationTokenSource? work = null;
        var handedOff = false;
        try
        {
            MessageId user;
            lock (session)
            {
                if (!session.Active)
                    throw UnknownSession(parameters.SessionId);
                if (key is not null && session.Inserted.TryGetValue(key, out var recorded))
                    return new PromptResponse { MessageId = recorded };

                work = new CancellationTokenSource();
                session.Work = work;
                user = new("user-" + Guid.NewGuid().ToString("n"));
            }

            var userUpdate = new UpdateSessionNotification
            {
                SessionId = parameters.SessionId,
                Update = SessionUpdate.FromUserMessage(user, parameters.Prompt)
            };
            session.History.Enqueue(userUpdate);
            if (key is not null)
                session.Inserted.Add(key, user);
            await client.SessionUpdateAsync(userUpdate, ct);

            _ = Task.Run(() => EchoAsync(parameters, session, work));
            handedOff = true;
            return new PromptResponse { MessageId = user };
        }
        finally
        {
            if (!handedOff)
                FinishWork(session, work);
        }
    }

    public ValueTask SessionCancelAsync(CancelSessionNotification parameters, CancellationToken ct)
    {
        if (_sessions.TryGetValue(parameters.SessionId.Value, out var session))
            lock (session)
                session.Work?.Cancel();
        return ValueTask.CompletedTask;
    }

    private async Task EchoAsync(PromptRequest parameters, Session session, CancellationTokenSource work)
    {
        try
        {
            var id = parameters.SessionId;
            await SendAsync(id, new { sessionUpdate = "state_update", state = "running" }, CancellationToken.None);
            if (!work.IsCancellationRequested)
            {
                var text = string.Concat(parameters.Prompt.OfType<ContentBlock.Text>().Select(block => block.Value.Text));
                var update = new UpdateSessionNotification
                {
                    SessionId = id,
                    Update = SessionUpdate.FromAgentMessage(new("agent-" + Guid.NewGuid().ToString("n")), ContentBlock.FromText(text))
                };
                await client.SessionUpdateAsync(update, CancellationToken.None);
                session.History.Enqueue(update);
            }
            await SendAsync(id, new
            {
                sessionUpdate = "state_update",
                state = "idle",
                stopReason = work.IsCancellationRequested ? "cancelled" : "end_turn"
            }, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
        }
        finally
        {
            FinishWork(session, work);
        }
    }

    private static void FinishWork(Session session, CancellationTokenSource? work)
    {
        lock (session)
        {
            session.Work = null;
            work?.Dispose();
        }
        session.Turns.Release();
    }

    private static void RequireAbsolute(AbsolutePath path)
    {
        if (!Path.IsPathFullyQualified(path.Value))
            throw new AcpRpcException(-32602, "A working directory must be an absolute path.");
    }

    private Task SendAsync<T>(SessionId id, T body, CancellationToken ct) =>
        client.SessionUpdateAsync(Update(id, JsonSerializer.SerializeToElement(body)), ct);

    private static UpdateSessionNotification Update(SessionId id, JsonElement body) => new()
    {
        SessionId = id,
        Update = body.Deserialize(V2AcpJsonContext.Default.SessionUpdate)!
    };

    private Session GetSession(SessionId id) =>
        _sessions.TryGetValue(id.Value, out var session) ? session : throw UnknownSession(id);

    private static AcpRpcException UnknownSession(SessionId id) =>
        new(-32002, "Unknown session.", JsonSerializer.SerializeToElement(new { sessionId = id.Value }));

    private sealed class Session(AbsolutePath cwd)
    {
        internal AbsolutePath Cwd { get; } = cwd;
        internal ConcurrentQueue<UpdateSessionNotification> History { get; } = new();
        internal Dictionary<string, MessageId> Inserted { get; } = new(StringComparer.Ordinal);
        internal SemaphoreSlim Turns { get; } = new(1);
        internal bool Active { get; set; } = true;
        internal CancellationTokenSource? Work { get; set; }
    }
}
