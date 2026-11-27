using System.Net;
using System.Text.Json;

namespace DotHarness.Acp.Transports.Remote;

public sealed partial class AcpHttpTransport
{
    private readonly Dictionary<string, TaskCompletionSource> _streams = new(StringComparer.Ordinal);

    private Task StartStreamAsync(string? session)
    {
        var key = session ?? "";
        TaskCompletionSource ready;
        lock (_gate)
        {
            if (_streams.TryGetValue(key, out var existing))
                return existing.Task;
            if (_streams.Count >= _options.MaxSessionStreams + 1L)
                return Task.FromException(new InvalidOperationException("ACP HTTP session stream limit exceeded."));

            _streams.Add(key, ready = new(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        _ = ReadStreamAsync(ready, key, session);
        return ready.Task;
    }

    private async Task ReadStreamAsync(TaskCompletionSource ready, string key, string? session)
    {
        var ct = _stop.Token;
        try
        {
            using var request = NewRequest(HttpMethod.Get, ConnectionId, session);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            VerifyVersion(response);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("ACP SSE stream was refused.", null, response.StatusCode);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, RemoteFrame.EventStream, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Expected an ACP text/event-stream response.");

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            ready.TrySetResult();
            await foreach (var bytes in SseEvents.ReadAsync(stream, _options.MaxMessageBytes, ct).ConfigureAwait(false))
            {
                using var doc = RemoteFrame.Parse(bytes, _options.MaxMessageBytes);
                var message = doc.RootElement;
                if (!RemoteFrame.IsV2(message))
                    throw new InvalidDataException("An ACP SSE event must contain a JSON-RPC 2.0 object.");
                LearnRoute(message, session);
                await _inbox.Writer.WriteAsync(bytes, ct).ConfigureAwait(false);
            }

            if (Volatile.Read(ref _disposed) == 0)
                throw new EndOfStreamException("An ACP SSE stream ended.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ready.TrySetCanceled(ct);
        }
        catch (Exception error)
        {
            ready.TrySetException(error);
            _ = ready.Task.Exception;
            if (Volatile.Read(ref _disposed) == 0)
                Stop(error);
        }
        finally
        {
            lock (_gate)
                _streams.Remove(key);
        }
    }

    private void LearnRoute(JsonElement message, string? streamSession)
    {
        if (RemoteFrame.Id(message) is not { } key)
            return;
        if (RemoteFrame.IsResponse(message))
        {
            Route? request;
            lock (_gate)
                _outbound.Remove(key, out request);
            if (request is not null && (request.ResultOnConnection ? null : request.Session) != streamSession)
                throw new InvalidDataException("An ACP response arrived on the wrong SSE stream.");

            if (RemoteFrame.ResultSession(message) is { } session)
            {
                if (!RemoteFrame.ValidSession(session))
                    throw new InvalidDataException("Invalid ACP HTTP session ID.");
                if (session != streamSession)
                    _ = StartStreamAsync(session);
            }
            return;
        }

        if (RemoteFrame.Text(message, "method") is null)
            return;
        var named = RemoteFrame.Session(message);
        if (named is not null && named != streamSession)
            throw new InvalidDataException("An ACP reverse request arrived on the wrong SSE stream.");
        lock (_gate)
        {
            if (_reverse.Count >= RemoteFrame.MaxRoutes
                || !_reverse.TryAdd(key, new(streamSession, RemoteFrame.Property(message, "id").Clone())))
                throw new InvalidDataException("An ACP reverse request ID is already active or the route limit was exceeded.");
        }
    }
}
