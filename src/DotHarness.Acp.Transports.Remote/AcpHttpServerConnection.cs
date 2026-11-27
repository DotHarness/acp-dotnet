using System.Text.Json;
using System.Threading.Channels;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.Transports.Remote;

internal sealed class AcpHttpServerConnection : IAcpTransport
{
    private readonly Channel<ReadOnlyMemory<byte>> _inbox;
    private readonly object _gate = new();
    private readonly Dictionary<string, ServerSseLane> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RequestRoute> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _reverse = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _initId;
    private long _queuedBytes;
    private bool _closed;
    private readonly TaskCompletionSource<ReadOnlyMemory<byte>> _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal AcpHttpServerConnection(AcpRemoteConnection identity, string initId, AcpRemoteOptions options)
    {
        Identity = identity;
        Limits = options;
        _initId = initId;
        Stopping = _stop.Token;
        _inbox = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(options.MaxBufferedMessages)
        {
            SingleReader = true
        });
        ConnectionStream = new ServerSseLane(options.MaxBufferedMessages);
    }

    private sealed record RequestRoute(string? Session, bool ResultOnConnection);

    internal AcpRemoteConnection Identity { get; }
    internal AcpRemoteOptions Limits { get; }
    internal CancellationToken Stopping { get; }
    internal Task<ReadOnlyMemory<byte>> Initialized => _initialized.Task;
    internal ServerSseLane ConnectionStream { get; }

    internal async Task InitializeAsync(ReadOnlyMemory<byte> frame, CancellationToken ct) =>
        await _inbox.Writer.WriteAsync(frame, ct).ConfigureAwait(false);

    internal async Task<int> ForwardAsync(ReadOnlyMemory<byte> frame, JsonElement root, string? header, CancellationToken ct)
    {
        var method = RemoteFrame.Text(root, "method");
        var parameters = RemoteFrame.Session(root);
        var id = RemoteFrame.Id(root);
        var replying = RemoteFrame.IsResponse(root);
        var cancelId = RemoteFrame.CancelId(root);
        string? registered = null;
        lock (_gate)
        {
            if (_closed)
                return 404;

            if (replying && id is not null && _reverse.TryGetValue(id, out var replySession))
            {
                if (!string.Equals(replySession, header, StringComparison.Ordinal))
                    return 400;
                _reverse.Remove(id);
            }
            else if (parameters is not null)
            {
                if (!string.Equals(parameters, header, StringComparison.Ordinal))
                    return 400;
            }
            else if (cancelId is not null && _requests.TryGetValue(cancelId, out var requestSession))
            {
                if (!string.Equals(requestSession.Session, header, StringComparison.Ordinal))
                    return 400;
            }
            else if (RemoteFrame.NeedsSession(method) && header is null)
            {
                return 400;
            }

            if (method is not null && id is not null)
            {
                if (_requests.Count >= RemoteFrame.MaxRoutes || !_requests.TryAdd(id, new(header, method == "session/load")))
                    return 409;
                registered = id;
            }
        }

        try
        {
            await _inbox.Writer.WriteAsync(frame, ct).ConfigureAwait(false);
            return 202;
        }
        catch (ChannelClosedException)
        {
            return 404;
        }
        catch
        {
            if (registered is not null)
                lock (_gate)
                    _requests.Remove(registered);
            throw;
        }
    }

    internal ServerSseLane? GetStream(string? session)
    {
        lock (_gate)
            return _closed ? null : session is null ? ConnectionStream : GetSessionStream(session);
    }

    internal void Consumed(int bytes)
    {
        lock (_gate)
            _queuedBytes -= bytes;
    }

    public async ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default)
    {
        while (await _inbox.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            if (_inbox.Reader.TryRead(out var item))
                return item;
        }
        return null;
    }

    public ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var doc = RemoteFrame.Parse(message, Limits.MaxMessageBytes);
        var root = doc.RootElement;
        if (!RemoteFrame.IsV2(root))
            throw new InvalidDataException("An ACP HTTP message must contain one JSON-RPC 2.0 object.");

        var id = RemoteFrame.Id(root);
        var response = RemoteFrame.IsResponse(root);
        var frame = message.ToArray();
        lock (_gate)
        {
            if (_closed)
                throw new EndOfStreamException("The ACP HTTP connection is closed.");
            if (response && id == _initId && _initialized.TrySetResult(frame))
                return ValueTask.CompletedTask;

            string? session;
            if (response && id is not null)
                session = _requests.Remove(id, out var route) && !route.ResultOnConnection ? route.Session : null;
            else
                session = RemoteFrame.Session(root);

            if (!response && id is not null && RemoteFrame.Text(root, "method") is not null
                && (_reverse.Count >= RemoteFrame.MaxRoutes || !_reverse.TryAdd(id, session)))
                throw new IOException("An ACP reverse request ID is already active or the route limit was exceeded.");

            var stream = session is null ? ConnectionStream : GetSessionStream(session);
            if (stream is null || _queuedBytes + frame.Length > 2L * Limits.MaxMessageBytes
                || !stream.TryWrite(frame))
                throw new IOException("ACP HTTP outbound buffer or session stream limit exceeded.");

            _queuedBytes += frame.Length;
        }
        return ValueTask.CompletedTask;
    }

    private ServerSseLane? GetSessionStream(string session)
    {
        if (!RemoteFrame.ValidSession(session))
            return null;
        if (_sessions.TryGetValue(session, out var stream))
            return stream;
        if (_sessions.Count >= Limits.MaxSessionStreams)
            return null;

        _sessions.Add(session, stream = new ServerSseLane(Limits.MaxBufferedMessages));
        return stream;
    }

    internal void Stop(Exception? error = null)
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            _inbox.Writer.TryComplete();
            ConnectionStream.Complete();
            foreach (var stream in _sessions.Values)
                stream.Complete();
            _initialized.TrySetException(error ?? new EndOfStreamException("The ACP HTTP connection closed during initialization."));
            _ = _initialized.Task.Exception;
        }
        _stop.Cancel();
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}

internal sealed class ServerSseLane
{
    private readonly Channel<ReadOnlyMemory<byte>> _queue;
    private int _leased;

    internal ServerSseLane(int limit) => _queue = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(limit)
    {
        SingleReader = true
    });

    internal bool TryAcquire() => Interlocked.CompareExchange(ref _leased, 1, 0) == 0;

    internal void Release() => Volatile.Write(ref _leased, 0);

    internal bool TryWrite(ReadOnlyMemory<byte> frame) => _queue.Writer.TryWrite(frame);

    internal IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAllAsync(CancellationToken ct) => _queue.Reader.ReadAllAsync(ct);

    internal void Complete() => _queue.Writer.TryComplete();
}
