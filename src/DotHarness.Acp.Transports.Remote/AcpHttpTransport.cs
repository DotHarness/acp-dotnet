using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.Transports.Remote;

public sealed partial class AcpHttpTransport : IAcpTransport
{
    private readonly Uri _endpoint;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly Action<HttpRequestMessage>? _configure;
    private readonly AcpRemoteOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<ReadOnlyMemory<byte>> _inbox;
    private readonly object _gate = new();
    private readonly Dictionary<string, Route> _outbound = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Route> _reverse = new(StringComparer.Ordinal);
    private string? _connectionId;
    private int _closed;
    private int _disposed;

    private sealed record Route(string? Session, JsonElement Id, bool ResultOnConnection = false);

    public AcpHttpTransport(Uri endpoint, CookieContainer? cookies = null,
        Action<HttpRequestMessage>? configureRequest = null, AcpRemoteOptions? options = null)
        : this(CreateClient(cookies), endpoint, configureRequest, options, ownsClient: true)
    {
    }

    /// <summary>The caller retains ownership of the HTTP client and configures its cookie handling.</summary>
    public AcpHttpTransport(HttpClient client, Uri endpoint,
        Action<HttpRequestMessage>? configureRequest = null, AcpRemoteOptions? options = null)
        : this(client, endpoint, configureRequest, options, ownsClient: false)
    {
    }

    private AcpHttpTransport(HttpClient client, Uri endpoint, Action<HttpRequestMessage>? configureRequest,
        AcpRemoteOptions? options, bool ownsClient)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https"))
            throw new ArgumentException("An absolute HTTP(S) endpoint is required.", nameof(endpoint));

        _client = client;
        _endpoint = endpoint;
        _configure = configureRequest;
        _ownsClient = ownsClient;
        _options = options ?? new();
        _options.Validate();
        _inbox = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(_options.MaxBufferedMessages)
        {
            SingleReader = true
        });
    }

    public string? ConnectionId => Volatile.Read(ref _connectionId);

    public async ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default)
    {
        while (await _inbox.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            if (_inbox.Reader.TryRead(out var frame))
                return frame;
        }
        return null;
    }

    public async ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _closed) != 0)
            throw new EndOfStreamException("The ACP HTTP transport is closed.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = linked.Token;
        using var document = RemoteFrame.Parse(message, _options.MaxMessageBytes);
        var root = document.RootElement;
        if (!RemoteFrame.IsV2(root))
            throw new InvalidDataException("ACP HTTP accepts one JSON-RPC 2.0 object per message.");

        if (ConnectionId is null)
            await InitializeAsync(message, root, token).ConfigureAwait(false);
        else
            await SendAsync(message, root, token).ConfigureAwait(false);
    }

    private async Task InitializeAsync(ReadOnlyMemory<byte> message, JsonElement frame, CancellationToken ct)
    {
        var id = RemoteFrame.Id(frame);
        if (id is null or "null" || RemoteFrame.Text(frame, "method") != "initialize")
            throw new InvalidOperationException("The first ACP HTTP message must be an initialize request with an ID.");

        using var request = NewRequest(HttpMethod.Post, null, null, message);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        VerifyVersion(response);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("ACP HTTP initialize was not accepted.", null, response.StatusCode);
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, RemoteFrame.Json, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ACP HTTP initialize response is not JSON.");

        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = await RemoteFrame.ReadBodyAsync(body, _options.MaxMessageBytes, ct).ConfigureAwait(false);
        using var decoded = RemoteFrame.Parse(bytes, _options.MaxMessageBytes);
        if (!RemoteFrame.IsV2(decoded.RootElement) || !RemoteFrame.IsResponse(decoded.RootElement)
            || !string.Equals(RemoteFrame.Id(decoded.RootElement), id, StringComparison.Ordinal))
            throw new InvalidDataException("ACP HTTP initialize response does not match its request.");

        if (response.Headers.TryGetValues(RemoteFrame.ConnectionHeader, out var ids))
        {
            var connection = ids.Single();
            if (!RemoteFrame.ValidSession(connection))
                throw new InvalidDataException("Invalid ACP HTTP connection ID.");
            Volatile.Write(ref _connectionId, connection);
        }
        else if (decoded.RootElement.TryGetProperty("result", out _))
        {
            throw new InvalidDataException("ACP HTTP initialize succeeded without a connection ID header.");
        }

        await _inbox.Writer.WriteAsync(bytes, ct).ConfigureAwait(false);
        if (ConnectionId is not null)
            _ = StartStreamAsync(session: null);
    }

    private async Task SendAsync(ReadOnlyMemory<byte> message, JsonElement frame, CancellationToken ct)
    {
        var method = RemoteFrame.Text(frame, "method");
        var session = RemoteFrame.Session(frame);
        var key = RemoteFrame.Id(frame);
        Route? route = null;
        var replying = RemoteFrame.IsResponse(frame);
        lock (_gate)
        {
            if (replying && key is not null && _reverse.TryGetValue(key, out var reverse))
                session = reverse.Session;
            else if (session is null && RemoteFrame.CancelId(frame) is { } cancellation
                     && _outbound.TryGetValue(cancellation, out var active))
                session = active.Session;

            if (method is not null && key is not null)
                route = new(session, RemoteFrame.Property(frame, "id").Clone(), method == "session/load");
        }

        if (session is not null && !RemoteFrame.ValidSession(session))
            throw new InvalidDataException("Invalid ACP HTTP session ID.");
        if (session is null && RemoteFrame.NeedsSession(method))
            throw new InvalidDataException("The ACP HTTP operation has no session ID.");

        var delivered = false;
        if (route is not null)
        {
            lock (_gate)
            {
                if (_outbound.Count >= RemoteFrame.MaxRoutes || !_outbound.TryAdd(key!, route))
                    throw new InvalidOperationException("An ACP HTTP request ID is already active or the route limit was exceeded.");
            }
        }

        try
        {
            var streamSession = session;
            if (streamSession is not null)
                await StartStreamAsync(streamSession).WaitAsync(ct).ConfigureAwait(false);

            using var request = NewRequest(HttpMethod.Post, ConnectionId, session, message);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            VerifyVersion(response);
            if (response.StatusCode != HttpStatusCode.Accepted)
            {
                if (route is not null && response.StatusCode is not
                    (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone))
                {
                    if (RemoveOutbound(key!))
                    {
                        var body = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            jsonrpc = "2.0",
                            id = route.Id,
                            error = new { code = -32603, message = "ACP HTTP request was rejected.", data = new { status = (int)response.StatusCode } }
                        });
                        await _inbox.Writer.WriteAsync(body, ct).ConfigureAwait(false);
                    }
                    return;
                }

                throw new HttpRequestException("ACP HTTP message was not accepted.", null, response.StatusCode);
            }

            delivered = true;
            if (replying && key is not null)
                lock (_gate)
                    _reverse.Remove(key);
        }
        finally
        {
            if (!delivered && route is not null)
                RemoveOutbound(key!);
        }
    }

    private bool RemoveOutbound(string id)
    {
        lock (_gate)
            return _outbound.Remove(id);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (ConnectionId is { } connection)
            {
                using var request = NewRequest(HttpMethod.Delete, connection, null);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            Stop();
            if (_ownsClient)
                _client.Dispose();
        }
    }

    private void Stop(Exception? error = null)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        _inbox.Writer.TryComplete(error);
        _stop.Cancel();
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string? connection, string? session,
        ReadOnlyMemory<byte>? payload = null)
    {
        var request = new HttpRequestMessage(method, _endpoint)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = _options.AllowHttp11 ? HttpVersionPolicy.RequestVersionOrLower : HttpVersionPolicy.RequestVersionExact
        };
        try
        {
            _configure?.Invoke(request);
            if (connection is not null)
                request.Headers.Add(RemoteFrame.ConnectionHeader, connection);
            if (session is not null)
                request.Headers.Add(RemoteFrame.SessionHeader, session);
            if (method == HttpMethod.Get)
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(RemoteFrame.EventStream));
            if (payload is { } bytes)
            {
                request.Content = new ReadOnlyMemoryContent(bytes);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(RemoteFrame.Json);
            }

            return request;
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    private void VerifyVersion(HttpResponseMessage response)
    {
        if (!_options.AllowHttp11 && response.Version != HttpVersion.Version20)
            throw new InvalidDataException("ACP Streamable HTTP requires HTTP/2.");
    }

    private static HttpClient CreateClient(CookieContainer? cookies) =>
        new(new SocketsHttpHandler { CookieContainer = cookies ?? new(), AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
}
