using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using DotHarness.Acp.Transport;
using Microsoft.AspNetCore.Http;

namespace DotHarness.Acp.Transports.Remote;

public sealed record AcpRemoteConnection(string ConnectionId, ClaimsPrincipal User, bool IsWebSocket);

public sealed class AcpRemoteServer : IAsyncDisposable
{
    private readonly Func<AcpRemoteConnection, IAcpTransport, CancellationToken, Task> _serve;
    private readonly Func<HttpContext, string?>? _binding;
    private readonly AcpRemoteOptions _options;
    private readonly ConcurrentDictionary<string, BoundConnection> _connections = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationToken _stoppingToken;
    private readonly SemaphoreSlim _capacity;
    private int _disposed;

    private sealed record BoundConnection(AcpHttpServerConnection Transport, string? Binding);

    public AcpRemoteServer(Func<AcpRemoteConnection, IAcpTransport, CancellationToken, Task> serve,
        AcpRemoteOptions? options = null, Func<HttpContext, string?>? connectionBinding = null)
    {
        _serve = serve ?? throw new ArgumentNullException(nameof(serve));
        _options = options ?? new();
        _options.Validate();
        _binding = connectionBinding;
        _capacity = new SemaphoreSlim(_options.MaxConnections);
        _stoppingToken = _stopping.Token;
    }

    public async Task HandleAsync(HttpContext context)
    {
        if (_stoppingToken.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (context.WebSockets.IsWebSocketRequest)
        {
            await UpgradeAsync(context).ConfigureAwait(false);
            return;
        }
        if (string.Equals(context.Request.Headers.Upgrade, "websocket", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            return;
        }

        if (!_options.AllowHttp11 && context.Request.Protocol != "HTTP/2")
        {
            context.Response.StatusCode = StatusCodes.Status505HttpVersionNotsupported;
            return;
        }

        if (!ValidHeader(context.Request, RemoteFrame.ConnectionHeader) || !ValidHeader(context.Request, RemoteFrame.SessionHeader))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        try
        {
            if (HttpMethods.IsPost(context.Request.Method))
                await PostAsync(context).ConfigureAwait(false);
            else if (HttpMethods.IsGet(context.Request.Method))
                await GetAsync(context).ConfigureAwait(false);
            else if (HttpMethods.IsDelete(context.Request.Method))
                Delete(context);
            else
            {
                context.Response.Headers.Allow = "GET, POST, DELETE";
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested || _stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task PostAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var ct = context.RequestAborted;
        if (!HasMediaType(request.ContentType, RemoteFrame.Json))
        {
            response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        byte[] bytes;
        JsonDocument message;
        try
        {
            bytes = await RemoteFrame.ReadBodyAsync(request.Body, _options.MaxMessageBytes, ct).ConfigureAwait(false);
            message = RemoteFrame.Parse(bytes, _options.MaxMessageBytes);
        }
        catch (InvalidDataException)
        {
            response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        catch (JsonException)
        {
            await WriteErrorAsync(context, 400, -32700, "Parse error.").ConfigureAwait(false);
            return;
        }

        using (message)
        {
            var root = message.RootElement;
            if (!RemoteFrame.IsV2(root) || (RemoteFrame.Text(root, "method") is null && !RemoteFrame.IsResponse(root)))
            {
                await WriteErrorAsync(context, 400, -32600, "Invalid request.").ConfigureAwait(false);
                return;
            }

            var connection = Header(request, RemoteFrame.ConnectionHeader);
            if (connection is null && RemoteFrame.Text(root, "method") == "initialize")
            {
                if (RemoteFrame.Id(root) is not { } id || id == "null")
                {
                    await WriteErrorAsync(context, 400, -32600, "Initialize requires a request ID.").ConfigureAwait(false);
                    return;
                }
                await InitializeAsync(context, bytes, id).ConfigureAwait(false);
                return;
            }

            if (!TryGetConnection(context, connection, out var handle))
                return;
            response.StatusCode = await handle.ForwardAsync(
                bytes, root, Header(request, RemoteFrame.SessionHeader), ct).ConfigureAwait(false);
        }
    }

    private async Task InitializeAsync(HttpContext context, ReadOnlyMemory<byte> bytes, string messageId)
    {
        if (!_capacity.Wait(0))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var id = Guid.NewGuid().ToString("n");
        var transport = new AcpHttpServerConnection(new(id, context.User, IsWebSocket: false), messageId, _options);
        try
        {
            _connections[id] = new BoundConnection(transport, _binding?.Invoke(context));
        }
        catch
        {
            _capacity.Release();
            transport.Stop();
            throw;
        }

        if (_stoppingToken.IsCancellationRequested)
        {
            Remove(id);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        _ = ServeHttpAsync(transport);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stoppingToken);
        try
        {
            await transport.InitializeAsync(bytes, linked.Token).ConfigureAwait(false);
            var initialized = await transport.Initialized.WaitAsync(linked.Token).ConfigureAwait(false);
            context.Response.Headers[RemoteFrame.ConnectionHeader] = id;
            context.Response.ContentType = RemoteFrame.Json;
            await context.Response.Body.WriteAsync(initialized, linked.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            Remove(id);
            if (!context.Response.HasStarted && !linked.IsCancellationRequested)
                await WriteErrorAsync(context, 500, -32603, "ACP initialize failed.").ConfigureAwait(false);
        }
    }

    private async Task ServeHttpAsync(AcpHttpServerConnection connection)
    {
        try
        {
            await _serve(connection.Identity, connection, connection.Stopping).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            connection.Stop(error);
        }
        finally
        {
            Remove(connection.Identity.ConnectionId);
        }
    }

    private async Task GetAsync(HttpContext context)
    {
        var request = context.Request;
        if (!request.Headers.Accept.Any(value => value is not null
                && value.Split(',').Any(media => HasMediaType(media, RemoteFrame.EventStream))))
        {
            context.Response.StatusCode = StatusCodes.Status406NotAcceptable;
            return;
        }
        var id = Header(request, RemoteFrame.ConnectionHeader);
        if (!TryGetConnection(context, id, out var connection))
            return;

        var session = Header(request, RemoteFrame.SessionHeader);
        var lane = connection.GetStream(session);
        if (lane is null || !lane.TryAcquire())
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        try
        {
            var response = context.Response;
            response.ContentType = RemoteFrame.EventStream;
            response.Headers.CacheControl = "no-cache";
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, connection.Stopping);
            var ct = linked.Token;
            await response.Body.WriteAsync(":\n\n"u8.ToArray(), ct).ConfigureAwait(false);
            await response.Body.FlushAsync(ct).ConfigureAwait(false);
            await foreach (var frame in lane.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await WriteSseAsync(response.Body, frame, ct).ConfigureAwait(false);
                    await response.Body.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    connection.Consumed(frame.Length);
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested || connection.Stopping.IsCancellationRequested)
        {
        }
        finally
        {
            lane.Release();
            if (session is null)
                Remove(id!);
        }
    }

    private void Delete(HttpContext context)
    {
        var id = Header(context.Request, RemoteFrame.ConnectionHeader);
        if (!TryGetConnection(context, id, out _))
            return;

        Remove(id!);
        context.Response.StatusCode = StatusCodes.Status202Accepted;
    }

    private bool TryGetConnection(HttpContext context, string? id, out AcpHttpServerConnection value)
    {
        value = null!;
        if (id is null)
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        else if (!_connections.TryGetValue(id, out var bound))
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        else if (_binding is not null && !string.Equals(bound.Binding, _binding(context), StringComparison.Ordinal))
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
        else
        {
            value = bound.Transport;
            return true;
        }
        return false;
    }

    private void Remove(string id)
    {
        if (_connections.TryRemove(id, out var bound))
        {
            _capacity.Release();
            bound.Transport.Stop();
        }
    }

    private async Task UpgradeAsync(HttpContext context)
    {
        if (!_capacity.Wait(0))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        try
        {
            var id = Guid.NewGuid().ToString("n");
            context.Response.Headers[RemoteFrame.ConnectionHeader] = id;
            var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            await using var transport = new AcpWebSocketTransport(socket, id, _options.MaxMessageBytes);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stoppingToken);
            using var interrupt = linked.Token.Register(static target => ((WebSocket)target!).Abort(), socket);
            try
            {
                await _serve(new(id, context.User, IsWebSocket: true), transport, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
            }
        }
        finally
        {
            _capacity.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stopping.Cancel();
            foreach (var connection in _connections.Keys)
                Remove(connection);
        }
        return ValueTask.CompletedTask;
    }

    private static bool ValidHeader(HttpRequest request, string name)
    {
        var values = request.Headers[name];
        return values.Count == 0 || (values.Count == 1 && values[0] is { } value && RemoteFrame.ValidSession(value));
    }

    private static string? Header(HttpRequest request, string name) => request.Headers[name].FirstOrDefault();

    private static bool HasMediaType(string? value, string expected) =>
        value is not null && string.Equals(value.Split(';', 2)[0].Trim(), expected, StringComparison.OrdinalIgnoreCase);

    private static async Task WriteErrorAsync(HttpContext context, int status, int code, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = RemoteFrame.Json;
        await JsonSerializer.SerializeAsync(context.Response.Body,
            new { jsonrpc = "2.0", id = (string?)null, error = new { code, message } }, cancellationToken: context.RequestAborted)
            .ConfigureAwait(false);
    }

    private static async Task WriteSseAsync(Stream stream, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        while (true)
        {
            var split = frame.Span.IndexOfAny((byte)'\r', (byte)'\n');
            await stream.WriteAsync("data: "u8.ToArray(), ct).ConfigureAwait(false);
            await stream.WriteAsync(split == -1 ? frame : frame[..split], ct).ConfigureAwait(false);
            await stream.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
            if (split == -1)
                break;

            var end = split + (frame.Span[split] == '\r' && split + 1 < frame.Length && frame.Span[split + 1] == '\n' ? 2 : 1);
            frame = frame[end..];
        }

        await stream.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
    }
}
