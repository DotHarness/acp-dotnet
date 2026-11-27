namespace DotHarness.Acp.Transport;

/// <summary>A duplex UTF-8 message transport. The caller uses one reader and serializes writes.</summary>
public interface IAcpTransport : IAsyncDisposable
{
    /// <summary>Reads one complete message, or returns null at clean EOF.</summary>
    ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default);

    ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default);
}
