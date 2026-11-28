using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.Rpc;

public sealed partial class AcpConnection : IWireInvoker, IAsyncDisposable
{
    private readonly IAcpTransport _transport;
    private readonly IWireDispatcher _dispatcher;
    private readonly AcpConnectionOptions _options;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writer = new(1);
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _lifetime;
    private readonly Dictionary<RpcId, PendingRequest> _pending = [];
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started;
    private bool _preStartDisposed;
    private Exception? _closed;
    private Exception? _fault;
    private Task _stopCallbacks = Task.CompletedTask;
    private Task _admission = Task.CompletedTask;
    private WireProfile? _profile;
    private long _nextId;

    public AcpConnection(IAcpTransport transport, IWireDispatcher dispatcher, AcpConnectionOptions? options = null)
        : this(transport, dispatcher, options, autoStart: true)
    {
    }

    internal AcpConnection(IAcpTransport transport, IWireDispatcher dispatcher, AcpConnectionOptions? options, bool autoStart)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _options = options ?? new AcpConnectionOptions();
        _lifetime = _stop.Token;
        if (autoStart)
            Start();
    }

    internal void Start()
    {
        lock (_gate)
        {
            if (_started || _closed is not null)
                return;
            _started = true;
            _ = Task.Run(ReadLoopAsync);
        }
    }

    public Task Completion => _completion.Task;

    internal void UseProtocolVersion(int version, bool fenceV1PromptReplies = false) =>
        Volatile.Write(ref _profile, new WireProfile(version == 1, version == 1 && fenceV1PromptReplies));

    private bool AllowNullRequestIds =>
        Volatile.Read(ref _profile)?.AllowNullRequestIds ?? _options.AllowNullRequestIds;

    private bool FenceV1PromptReplies =>
        Volatile.Read(ref _profile)?.FenceV1PromptReplies ?? _options.FenceV1PromptReplies;

    private sealed record WireProfile(bool AllowNullRequestIds, bool FenceV1PromptReplies);

    public Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken ct) =>
        RequestAsync(method, parameters, AcpRequestCancellation.LocalWaitOnly, ct);

    public async Task<TResult> RequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        JsonTypeInfo<TParams> paramsTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo,
        AcpRequestCancellation cancellation = AcpRequestCancellation.LocalWaitOnly,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paramsTypeInfo);
        ArgumentNullException.ThrowIfNull(resultTypeInfo);
        var encoded = JsonSerializer.SerializeToElement(parameters, paramsTypeInfo);
        var result = await RequestAsync(method, encoded, cancellation, ct).ConfigureAwait(false);
        return result.Deserialize(resultTypeInfo)!;
    }

    public Task NotifyAsync<TParams>(
        string method,
        TParams parameters,
        JsonTypeInfo<TParams> paramsTypeInfo,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paramsTypeInfo);
        return NotifyAsync(method, JsonSerializer.SerializeToElement(parameters, paramsTypeInfo), ct);
    }

    public async Task<JsonElement> RequestAsync(
        string method, JsonElement parameters, AcpRequestCancellation cancellation, CancellationToken ct = default)
    {
        ValidateCall(method, parameters, ct);
        if (cancellation is not (AcpRequestCancellation.LocalWaitOnly or AcpRequestCancellation.NotifyPeer))
            throw new ArgumentOutOfRangeException(nameof(cancellation));

        var id = new RpcId(JsonValueKind.Number, Interlocked.Increment(ref _nextId));
        var pending = new PendingRequest(FenceV1PromptReplies && method == "session/prompt"
            ? RpcEnvelope.GetSessionId(parameters)
            : null);
        var frame = RpcEnvelope.Request(method, parameters, id);
        lock (_gate)
        {
            ThrowIfClosed();
            _pending.Add(id, pending);
        }

        var writing = WriteAsync(frame, ct);
        try
        {
            await writing.WaitAsync(ct).ConfigureAwait(false);
            return await pending.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            bool cancelPeer;
            lock (_gate)
            {
                cancelPeer = _pending.Remove(id) && !pending.ReplyReceived
                    && cancellation == AcpRequestCancellation.NotifyPeer;
            }
            _ = FinishCancelledWriteAsync(writing, cancelPeer ? id : null);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(id);
                _ = pending.Completion.Task.Exception;
            }
        }
    }

    public async Task NotifyAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        ValidateCall(method, parameters, ct);
        var writing = WriteAsync(RpcEnvelope.Request(method, parameters, null), ct);
        try
        {
            await writing.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = FinishCancelledWriteAsync(writing, null);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Close(new ObjectDisposedException(nameof(AcpConnection)));
        bool cleanupPreStart;
        lock (_gate)
        {
            cleanupPreStart = !_started && !_preStartDisposed;
            if (cleanupPreStart)
                _preStartDisposed = true;
        }

        if (cleanupPreStart)
        {
            Exception? disposeFault = null;
            try
            {
                await _transport.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                disposeFault = error;
            }

            try
            {
                await _stopCallbacks.ConfigureAwait(false);
            }
            catch (AggregateException)
            {
            }
            _stop.Dispose();

            if (disposeFault is not null)
                _completion.TrySetException(disposeFault);
            else
                _completion.TrySetResult();
            return;
        }

        try
        {
            await _completion.Task.ConfigureAwait(false);
        }
        catch when (_fault is not null)
        {
            // The connection failure is exposed through Completion.
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested
                && await _transport.ReadMessageAsync(_lifetime).ConfigureAwait(false) is { } frame)
            {
                Receive(frame);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Close(error, error);
        }
        finally
        {
            Close(new EndOfStreamException("The ACP connection closed."));
            try
            {
                await _transport.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _fault ??= error;
            }

            try
            {
                await _stopCallbacks.ConfigureAwait(false);
            }
            catch (AggregateException)
            {
                // Lifetime cancellation is terminal even if a cancellation callback fails.
            }
            _stop.Dispose();

            if (_fault is not null)
                _completion.TrySetException(_fault);
            else
                _completion.TrySetResult();
        }
    }

    private void Close(Exception reason, Exception? fault = null)
    {
        lock (_gate)
        {
            if (_closed is not null)
                return;
            _closed = reason;
            _fault = fault;
            foreach (var pending in _pending.Values)
                pending.Completion.TrySetException(reason);
            _pending.Clear();
            foreach (var incoming in _incoming.Values)
                incoming.Cancel();
            _incoming.Clear();
            _notificationTails.Clear();
            _updateTails.Clear();
            _stopCallbacks = _stop.CancelAsync();
        }
    }

    private void Admit(Func<Task> dispatch)
    {
        if (!_options.OrderHandlerAdmission)
        {
            _ = Task.Run(dispatch);
            return;
        }

        _admission = _admission.ContinueWith(
            static (previous, state) => { _ = ((Func<Task>)state!)(); },
            dispatch, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void ThrowIfClosed()
    {
        if (_closed is not null)
            throw _closed;
    }

    private async Task WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        using var waiting = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime)
            : null;
        var waitToken = waiting?.Token ?? _lifetime;
        lock (_gate)
            ThrowIfClosed();
        try
        {
            await _writer.WaitAsync(waitToken).ConfigureAwait(false);
            try
            {
                waitToken.ThrowIfCancellationRequested();
                // Only connection closure can interrupt a frame already being written.
                await _transport.WriteMessageAsync(frame, _lifetime).ConfigureAwait(false);
            }
            finally
            {
                _writer.Release();
            }
        }
        catch (OperationCanceledException) when (waitToken.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
                ThrowIfClosed();
            throw;
        }
        catch (Exception error)
        {
            Close(error, error);
            throw;
        }
    }

    private async Task FinishCancelledWriteAsync(Task writing, RpcId? cancel)
    {
        try
        {
            await writing.ConfigureAwait(false);
            if (cancel is { } id)
                await WriteAsync(RpcEnvelope.Cancel(id), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // A partial or failed write must not be followed by a cancellation notification.
        }
    }

    private static void ValidateCall(string method, JsonElement parameters, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (!RpcEnvelope.ValidParameters(parameters))
            throw new ArgumentException("JSON-RPC parameters must be structured data.", nameof(parameters));
        ct.ThrowIfCancellationRequested();
    }

    private sealed class PendingRequest(string? sessionId)
    {
        internal string? SessionId { get; } = sessionId;
        internal bool ReplyReceived { get; set; }
        internal TaskCompletionSource<JsonElement> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
