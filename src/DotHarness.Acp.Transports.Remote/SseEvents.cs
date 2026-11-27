using System.Runtime.CompilerServices;
using System.Text;

namespace DotHarness.Acp.Transports.Remote;

internal static class SseEvents
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async IAsyncEnumerable<byte[]> ReadAsync(Stream stream, int limit,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var input = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var chars = new char[4096];
        var line = new StringBuilder();
        var data = new StringBuilder();
        var beginning = true;
        var skipLf = false;
        var hasData = false;
        int read;
        while ((read = await input.ReadAsync(chars.AsMemory(), ct).ConfigureAwait(false)) != 0)
        {
            for (var i = 0; i < read; i++)
            {
                var ch = chars[i];
                if (beginning)
                {
                    beginning = false;
                    if (ch == '\uFEFF')
                        continue;
                }

                if (skipLf)
                {
                    skipLf = false;
                    if (ch == '\n')
                        continue;
                }

                if (ch is not ('\r' or '\n'))
                {
                    if (line.Length >= (long)limit + 6)
                        throw new InvalidDataException("An ACP SSE line exceeds the configured size limit.");
                    line.Append(ch);
                    continue;
                }

                skipLf = ch == '\r';
                if (line.Length == 0)
                {
                    if (hasData)
                    {
                        var bytes = Utf8.GetBytes(data.ToString());
                        if (bytes.Length > limit)
                            throw new InvalidDataException("An ACP SSE event exceeds the configured size limit.");
                        data.Clear();
                        hasData = false;
                        yield return bytes;
                    }
                    continue;
                }

                var field = line.ToString();
                line.Clear();
                if (field != "data" && !field.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                var offset = field == "data" ? field.Length : field.Length > 5 && field[5] == ' ' ? 6 : 5;
                if (data.Length + (long)field.Length - offset + (hasData ? 1 : 0) > limit)
                    throw new InvalidDataException("An ACP SSE event exceeds the configured size limit.");
                if (hasData)
                    data.Append('\n');
                data.Append(field, offset, field.Length - offset);
                hasData = true;
            }
        }
    }
}
