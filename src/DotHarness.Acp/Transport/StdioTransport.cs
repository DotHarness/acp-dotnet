using System.Buffers;
using System.Text;

namespace DotHarness.Acp.Transport;

public sealed class StdioTransport : IAcpTransport
{
    private const int DefaultMaxMessageBytes = 16 * 1024 * 1024;
    private const byte LineFeed = (byte)'\n';
    private const byte CarriageReturn = (byte)'\r';
    private static readonly byte[] Newline = [LineFeed];
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly bool _leaveOpen;
    private readonly int _maxMessageBytes;
    private readonly byte[] _readBuffer = new byte[8192];
    private int _offset;
    private int _end;
    private ArrayBufferWriter<byte>? _partialFrame;
    private int _disposed;

    public StdioTransport(Stream input, Stream output, bool leaveOpen = false, int maxMessageBytes = DefaultMaxMessageBytes)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMessageBytes);
        if (!input.CanRead)
            throw new ArgumentException("The input stream must be readable.", nameof(input));
        if (!output.CanWrite)
            throw new ArgumentException("The output stream must be writable.", nameof(output));

        _input = input;
        _output = output;
        _leaveOpen = leaveOpen;
        _maxMessageBytes = maxMessageBytes;
    }

    public static StdioTransport OpenStandardStreams(int maxMessageBytes = DefaultMaxMessageBytes) =>
        new(Console.OpenStandardInput(), Console.OpenStandardOutput(), leaveOpen: true, maxMessageBytes);

    public async ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();

        while (true)
        {
            var newline = Array.IndexOf(_readBuffer, LineFeed, _offset, _end - _offset);
            if (newline >= 0)
            {
                var start = _offset;
                _offset = newline + 1;
                return FinishFrame(_readBuffer.AsSpan(start, newline - start));
            }

            if (_offset < _end)
            {
                Append(_readBuffer.AsSpan(_offset, _end - _offset));
                _offset = _end;
            }

            var read = await _input.ReadAsync(_readBuffer.AsMemory(), ct).ConfigureAwait(false);
            _offset = 0;
            _end = read;
            if (read == 0)
            {
                if (_partialFrame is not null)
                    throw new EndOfStreamException("The ACP stream ended before the frame delimiter.");
                return null;
            }
        }
    }

    public async ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        Validate(message.Span);

        await _output.WriteAsync(message, ct).ConfigureAwait(false);
        await _output.WriteAsync(Newline.AsMemory(), ct).ConfigureAwait(false);
        await _output.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || _leaveOpen)
            return;

        try
        {
            await _output.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (!ReferenceEquals(_input, _output))
                await _input.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        var length = (long)(_partialFrame?.WrittenCount ?? 0) + bytes.Length;
        // A CR may be the first byte of a delimiter split across reads.
        if (length > _maxMessageBytes + (bytes[^1] == CarriageReturn ? 1L : 0L))
            throw FrameTooLong();

        (_partialFrame ??= new ArrayBufferWriter<byte>(bytes.Length)).Write(bytes);
    }

    private ReadOnlyMemory<byte> FinishFrame(ReadOnlySpan<byte> tail)
    {
        if (_partialFrame is null)
        {
            if (!tail.IsEmpty && tail[^1] == CarriageReturn)
                tail = tail[..^1];
            Validate(tail);
            return tail.ToArray();
        }

        try
        {
            if (!tail.IsEmpty)
                Append(tail);

            var frame = _partialFrame.WrittenMemory;
            if (frame.Span[^1] == CarriageReturn)
                frame = frame[..^1];
            Validate(frame.Span);
            return frame;
        }
        finally
        {
            _partialFrame = null;
        }
    }

    private void Validate(ReadOnlySpan<byte> message)
    {
        if (message.Length > _maxMessageBytes)
            throw FrameTooLong();
        if (message.IndexOfAny(LineFeed, CarriageReturn) >= 0)
            throw new InvalidDataException("An ACP message must not contain an embedded line break.");

        try
        {
            Utf8.GetCharCount(message);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("An ACP message must be valid UTF-8.", error);
        }
    }

    private InvalidDataException FrameTooLong() =>
        new($"The ACP frame exceeds the limit of {_maxMessageBytes} bytes.");

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
