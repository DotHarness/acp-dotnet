namespace DotHarness.Acp.Transports.Remote;

public sealed class AcpRemoteOptions
{
    public int MaxMessageBytes { get; init; } = 16 * 1024 * 1024;
    public int MaxBufferedMessages { get; init; } = 64;
    public int MaxConnections { get; init; } = 128;
    public int MaxSessionStreams { get; init; } = 64;

    /// <summary>Allows HTTP/1.1 for experimental peers whose HTTP stack cannot negotiate HTTP/2.</summary>
    public bool AllowHttp11 { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxMessageBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxBufferedMessages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxConnections);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxSessionStreams);
    }
}
