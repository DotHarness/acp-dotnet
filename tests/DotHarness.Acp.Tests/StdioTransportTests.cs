using System.Text;
using DotHarness.Acp.Transport;
using Xunit;

namespace DotHarness.Acp.Tests;

public sealed class StdioTransportTests
{
    [Fact]
    public async Task FramesUtf8AcrossCrLfAndLfWithoutChangingMessageBytes()
    {
        const string first = """{"message":"你好"}""";
        const string second = """{"message":"héllo"}""";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(first + "\r\n" + second + "\n"));
        using var output = new MemoryStream();
        await using var transport = new StdioTransport(input, output, leaveOpen: true);

        Assert.Equal(first, await ReadTextAsync(transport));
        Assert.Equal(second, await ReadTextAsync(transport));
        Assert.Null(await transport.ReadMessageAsync());

        await transport.WriteMessageAsync(Encoding.UTF8.GetBytes(second));

        Assert.Equal(Encoding.UTF8.GetBytes(second + "\n"), output.ToArray());
    }

    [Fact]
    public async Task DoesNotDeliverAnUnterminatedFrameOnEof()
    {
        using var input = new MemoryStream("""{"method":"_truncated"}"""u8.ToArray());
        using var output = new MemoryStream();
        await using var transport = new StdioTransport(input, output, leaveOpen: true);

        var error = await Record.ExceptionAsync(async () => { _ = await transport.ReadMessageAsync(); });

        Assert.True(error is IOException or InvalidDataException, $"Expected a framing error, received {error}.");
    }

    [Fact]
    public async Task EnforcesMessageLimitInBytesBeforeDeliveringAnOversizedFrame()
    {
        const string frame = """{"text":"漢"}""";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(frame + "\n"));
        using var output = new MemoryStream();
        var limit = Encoding.UTF8.GetByteCount(frame) - 1;
        await using var transport = new StdioTransport(input, output, leaveOpen: true, maxMessageBytes: limit);

        var error = await Record.ExceptionAsync(async () => { _ = await transport.ReadMessageAsync(); });

        Assert.True(error is IOException or InvalidDataException, $"Expected a size limit error, received {error}.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HonorsStreamOwnership(bool leaveOpen)
    {
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        var transport = new StdioTransport(input, output, leaveOpen: leaveOpen);

        await transport.DisposeAsync();

        Assert.Equal(leaveOpen, input.CanRead);
        Assert.Equal(leaveOpen, output.CanWrite);
    }

    private static async Task<string?> ReadTextAsync(StdioTransport transport)
    {
        var frame = await transport.ReadMessageAsync();
        return frame is { } value ? Encoding.UTF8.GetString(value.Span) : null;
    }
}
