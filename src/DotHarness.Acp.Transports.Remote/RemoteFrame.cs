using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DotHarness.Acp.Transports.Remote;

internal static class RemoteFrame
{
    internal const string ConnectionHeader = "Acp-Connection-Id";
    internal const string SessionHeader = "Acp-Session-Id";
    internal const string EventStream = "text/event-stream";
    internal const string Json = "application/json";
    internal const int MaxRoutes = 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static JsonDocument Parse(ReadOnlyMemory<byte> bytes, int limit)
    {
        if (bytes.Length > limit)
            throw new InvalidDataException("ACP message exceeds the configured size limit.");
        try
        {
            StrictUtf8.GetCharCount(bytes.Span);
        }
        catch (DecoderFallbackException error)
        {
            throw new JsonException("ACP message is not valid UTF-8.", error);
        }
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    internal static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            ? property
            : default;

    internal static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    internal static string? Id(JsonElement frame) => IdValue(Property(frame, "id"));

    internal static string? IdValue(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String => "s:" + id.GetString(),
        JsonValueKind.Number when id.TryGetInt64(out var number) => "n:" + number.ToString(CultureInfo.InvariantCulture),
        JsonValueKind.Null => "null",
        _ => null
    };

    internal static bool IsResponse(JsonElement frame) =>
        frame.ValueKind == JsonValueKind.Object && !frame.TryGetProperty("method", out _)
        && Id(frame) is not null && (frame.TryGetProperty("result", out _) ^ frame.TryGetProperty("error", out _));

    internal static bool IsV2(JsonElement frame) =>
        Property(frame, "jsonrpc") is { ValueKind: JsonValueKind.String } version && version.ValueEquals("2.0");

    internal static string? Session(JsonElement message) => Text(Property(message, "params"), "sessionId");

    internal static string? ResultSession(JsonElement message) => Text(Property(message, "result"), "sessionId");

    internal static string? CancelId(JsonElement message) =>
        Text(message, "method") == "$/cancel_request" ? IdValue(Property(Property(message, "params"), "requestId")) : null;

    internal static bool NeedsSession(string? method) => method is
        "session/cancel" or "session/close" or "session/delete" or "session/fork" or "session/load"
        or "session/prompt" or "session/resume" or "session/set_config_option" or "session/set_mode" or "session/set_model";

    internal static bool ValidSession(string session) => session.Length is > 0 and <= 512
        && session.All(ch => ch is >= '!' and <= '~' && ch != ',');

    internal static async Task<byte[]> ReadBodyAsync(Stream stream, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(limit, 8192)];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + read > limit)
                throw new InvalidDataException("ACP message exceeds the configured size limit.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
