using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using DotHarness.Acp.Transport;

namespace DotHarness.Acp.Transports.Remote;

public sealed class AcpWebSocketTransport : IAcpTransport
{
    private readonly WebSocket _socket;
    private readonly int _limit;
    private readonly byte[] _readBuffer = new byte[8192];
    private int _disposed;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal AcpWebSocketTransport(WebSocket socket, string? connectionId, int limit)
    {
        _socket = socket;
        ConnectionId = connectionId;
        _limit = limit;
    }

    public string? ConnectionId { get; }

    public static async Task<AcpWebSocketTransport> ConnectAsync(
        Uri endpoint, Action<ClientWebSocketOptions>? configure = null, CookieContainer? cookies = null,
        CancellationToken ct = default, AcpRemoteOptions? options = null)
    {
        options ??= new();
        options.Validate();
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.Cookies = cookies ?? new CookieContainer();
            socket.Options.CollectHttpResponseDetails = true;
            configure?.Invoke(socket.Options);
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            string? id = null;
            if (socket.HttpResponseHeaders?.TryGetValue(RemoteFrame.ConnectionHeader, out var ids) == true)
                id = ids.SingleOrDefault();
            return new AcpWebSocketTransport(socket, id, options.MaxMessageBytes);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default)
    {
        while (true)
        {
            var buffer = new ArrayBufferWriter<byte>();
            ValueWebSocketReceiveResult part;
            do
            {
                part = await _socket.ReceiveAsync(_readBuffer.AsMemory(), ct).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close)
                    return null;

                if (part.MessageType == WebSocketMessageType.Text)
                {
                    if (buffer.WrittenCount + (long)part.Count > _limit)
                        throw new InvalidDataException("ACP WebSocket message exceeds the configured size limit.");
                    buffer.Write(_readBuffer.AsSpan(0, part.Count));
                }
            } while (!part.EndOfMessage);

            if (part.MessageType == WebSocketMessageType.Text)
            {
                EnsureUtf8(buffer.WrittenSpan);
                return buffer.WrittenMemory;
            }
        }
    }

    public async ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default)
    {
        if (message.Length > _limit)
            throw new InvalidDataException("ACP WebSocket message exceeds the configured size limit.");
        EnsureUtf8(message.Span);
        await _socket.SendAsync(message, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException)
        {
        }
        finally
        {
            _socket.Dispose();
        }
    }

    private static void EnsureUtf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            Utf8.GetCharCount(bytes);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("ACP WebSocket text is not valid UTF-8.", error);
        }
    }
}
