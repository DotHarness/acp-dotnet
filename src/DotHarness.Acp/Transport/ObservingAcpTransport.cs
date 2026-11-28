namespace DotHarness.Acp.Transport;

public sealed class ObservingAcpTransport : IAcpTransport
{
    private readonly IAcpTransport _inner;
    private readonly Action<ReadOnlyMemory<byte>>? _onRead;
    private readonly Action<ReadOnlyMemory<byte>>? _onWrite;
    private readonly TimeSpan? _writeTimeout;

    public ObservingAcpTransport(
        IAcpTransport inner,
        Action<ReadOnlyMemory<byte>>? onRead = null,
        Action<ReadOnlyMemory<byte>>? onWrite = null,
        TimeSpan? writeTimeout = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (writeTimeout is { } timeout && timeout != Timeout.InfiniteTimeSpan && timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(writeTimeout), "Write timeout must be positive or infinite.");
        _onRead = onRead;
        _onWrite = onWrite;
        _writeTimeout = writeTimeout == Timeout.InfiniteTimeSpan ? null : writeTimeout;
    }

    public async ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default)
    {
        var frame = await _inner.ReadMessageAsync(ct).ConfigureAwait(false);
        if (frame is { } bytes)
            _onRead?.Invoke(bytes);
        return frame;
    }

    public async ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default)
    {
        _onWrite?.Invoke(message);
        if (_writeTimeout is not { } timeout)
        {
            await _inner.WriteMessageAsync(message, ct).ConfigureAwait(false);
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await _inner.WriteMessageAsync(message, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"ACP transport write timed out after {timeout.TotalSeconds:F0}s.", error);
        }
    }

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
