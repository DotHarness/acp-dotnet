using System.Text.Json;
using DotHarness.Acp.Protocol;

namespace DotHarness.Acp.Rpc;

public sealed partial class AcpConnection
{
    private readonly Dictionary<RpcId, IncomingRequest> _incoming = [];

    private void Receive(ReadOnlyMemory<byte> bytes)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, RpcEnvelope.ReadOptions);
        }
        catch (JsonException)
        {
            QueueError(RpcId.Null, -32700, "Parse error.");
            return;
        }

        using (document)
        {
            var frame = document.RootElement;
            if (frame.ValueKind != JsonValueKind.Object)
            {
                QueueError(RpcId.Null, -32600, "Invalid request.");
                return;
            }

            var hasResult = frame.TryGetProperty("result", out var result);
            var hasError = frame.TryGetProperty("error", out var error);
            if (!frame.TryGetProperty("method", out var method))
            {
                if (hasResult || hasError)
                    ReceiveReply(frame, hasResult, result, hasError, error);
                else
                    QueueError(RpcId.Null, -32600, "Invalid request.");
                return;
            }

            var hasId = frame.TryGetProperty("id", out var idValue);
            frame.TryGetProperty("params", out var parameters);
            RpcId id = default;
            if (!RpcEnvelope.IsVersionTwo(frame)
                || hasResult || hasError
                || method.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(method.GetString())
                || (hasId && !RpcId.TryRead(idValue, AllowNullRequestIds && !IsV2Initialize(method, parameters), out id)))
            {
                QueueError(RpcId.Null, -32600, "Invalid request.");
                return;
            }

            if (!RpcEnvelope.ValidParameters(parameters))
            {
                if (hasId)
                    QueueError(id, -32602, "Invalid parameters.");
                else
                    _ = Task.Run(() => ReportNotificationError(new AcpRpcException(-32602, "Invalid parameters.")));
                return;
            }

            var name = method.GetString()!;
            var data = parameters.ValueKind == JsonValueKind.Undefined ? default : parameters.Clone();
            if (hasId)
                QueueRequest(id, name, data);
            else if (name == RpcEnvelope.CancelMethod)
                CancelRequest(data);
            else
                QueueNotification(name, data);
        }
    }

    private static bool IsV2Initialize(JsonElement method, JsonElement parameters) =>
        method.ValueEquals("initialize")
        && parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty("protocolVersion", out var version)
        && version.ValueKind == JsonValueKind.Number
        && version.TryGetInt32(out var value) && value >= 2;

    private void ReceiveReply(JsonElement frame, bool hasResult, JsonElement result, bool hasError, JsonElement error)
    {
        if (!frame.TryGetProperty("id", out var value) || !RpcId.TryRead(value, allowNull: true, out var id))
            return;

        Task? fence;
        PendingRequest pending;
        AcpRpcException? failure = null;
        if (hasResult == hasError || !RpcEnvelope.IsVersionTwo(frame)
            || (hasError && !RpcEnvelope.TryReadError(error, out failure)))
        {
            failure = new AcpRpcException(-32600, "Invalid JSON-RPC response.");
        }

        var reply = failure is null && hasResult ? result.Clone() : default;
        lock (_gate)
        {
            if (!_pending.TryGetValue(id, out var found) || found.ReplyReceived)
                return;

            pending = found;
            pending.ReplyReceived = true;
            fence = pending.SessionId is { } session ? _updateTails.GetValueOrDefault(session) : null;
            if (fence is null)
            {
                CompleteReply(id, pending, reply, failure);
                return;
            }
        }

        _ = CompleteAfterUpdatesAsync(id, pending, reply, failure, fence);
    }

    private async Task CompleteAfterUpdatesAsync(
        RpcId id, PendingRequest request, JsonElement result, AcpRpcException? error, Task fence)
    {
        try
        {
            await fence.WaitAsync(_lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }

        lock (_gate)
            CompleteReply(id, request, result, error);
    }

    private void CompleteReply(RpcId id, PendingRequest request, JsonElement result, AcpRpcException? error)
    {
        if (!_pending.Remove(id))
            return;
        if (error is null)
            request.Completion.TrySetResult(result);
        else
            request.Completion.TrySetException(error);
    }

    private void QueueRequest(RpcId id, string method, JsonElement parameters)
    {
        IncomingRequest request;
        lock (_gate)
        {
            if (_closed is not null)
                return;
            if (_incoming.ContainsKey(id))
            {
                QueueError(id, -32600, "Request ID already in use.");
                return;
            }

            request = new IncomingRequest();
            _incoming.Add(id, request);
        }
        Admit(() => RunRequestAsync(id, method, parameters, request));
    }

    private async Task RunRequestAsync(RpcId id, string method, JsonElement parameters, IncomingRequest request)
    {
        ReadOnlyMemory<byte> reply;
        var succeeded = false;
        var context = new AcpRequestContext(method);
        try
        {
            var token = request.Source.Token;
            token.ThrowIfCancellationRequested();
            JsonElement result;
            using (context.Enter())
            {
                result = await _dispatcher.DispatchRequestAsync(method, DispatchParameters(method, parameters), token)
                    .ConfigureAwait(false);
            }
            reply = RpcEnvelope.Result(id, result);
            succeeded = true;
        }
        catch (UnknownAcpMethodException)
        {
            reply = RpcEnvelope.Error(id, -32601, "Method not found.");
        }
        catch (JsonException)
        {
            reply = RpcEnvelope.Error(id, -32602, "Invalid parameters.");
        }
        catch (OperationCanceledException) when (request.Source.IsCancellationRequested)
        {
            reply = RpcEnvelope.Error(id, -32800, "Request cancelled.");
        }
        catch (AcpRpcException error)
        {
            reply = RpcEnvelope.Error(id, error.Code, error.Message, error.ErrorData);
        }
        catch (Exception)
        {
            reply = RpcEnvelope.Error(id, -32603, "Internal error.");
        }

        var callbacks = context.TakeCallbacks();
        lock (_gate)
            _incoming.Remove(id);
        var written = false;
        try
        {
            written = await WriteReplyAsync(reply).ConfigureAwait(false);
        }
        finally
        {
            await request.DisposeAsync().ConfigureAwait(false);
        }

        if (succeeded && written && callbacks is { Count: > 0 })
            _ = RunAfterReplyAsync(callbacks);
    }

    private async Task RunAfterReplyAsync(IReadOnlyList<Func<CancellationToken, Task>> callbacks)
    {
        foreach (var callback in callbacks)
        {
            if (_lifetime.IsCancellationRequested)
                return;
            try
            {
                await callback(_lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                ReportNotificationError(error);
            }
        }
    }

    private void CancelRequest(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("requestId", out var value)
            || !RpcId.TryRead(value, AllowNullRequestIds, out var id))
        {
            _ = Task.Run(() => ReportNotificationError(new AcpRpcException(-32602, "Invalid cancellation parameters.")));
            return;
        }

        lock (_gate)
        {
            if (_incoming.TryGetValue(id, out var request))
                request.Cancel();
        }
    }

    private void QueueError(RpcId id, int code, string message) =>
        _ = Task.Run(() => WriteReplyAsync(RpcEnvelope.Error(id, code, message)));

    private async Task<bool> WriteReplyAsync(ReadOnlyMemory<byte> reply)
    {
        try
        {
            await WriteAsync(reply, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            // WriteAsync terminates the connection on transport failure.
            return false;
        }
    }

    private static JsonElement DispatchParameters(string method, JsonElement parameters) =>
        parameters.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null && !method.StartsWith('_')
            ? RpcEnvelope.EmptyParameters
            : parameters;

    private sealed class IncomingRequest
    {
        private Task? _cancelling;
        internal CancellationTokenSource Source { get; } = new();

        internal void Cancel() => _cancelling ??= Source.CancelAsync();

        internal async ValueTask DisposeAsync()
        {
            try
            {
                if (_cancelling is not null)
                    await _cancelling.ConfigureAwait(false);
            }
            catch (AggregateException)
            {
                // Handler callbacks cannot interfere with resource cleanup.
            }
            finally
            {
                Source.Dispose();
            }
        }
    }
}
