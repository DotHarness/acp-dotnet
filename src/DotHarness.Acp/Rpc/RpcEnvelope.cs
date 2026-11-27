using System.Buffers;
using System.Text.Json;

namespace DotHarness.Acp.Rpc;

internal readonly record struct RpcId(JsonValueKind Kind, long Number = 0, string? Text = null)
{
    internal static RpcId Null => new(JsonValueKind.Null);

    internal static bool TryRead(JsonElement value, bool allowNull, out RpcId id)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                id = new(JsonValueKind.String, Text: value.GetString());
                return true;
            case JsonValueKind.Number when value.TryGetInt64(out var number):
                id = new(JsonValueKind.Number, number);
                return true;
            case JsonValueKind.Null when allowNull:
                id = Null;
                return true;
            default:
                id = default;
                return false;
        }
    }

    internal void Write(Utf8JsonWriter writer, string property)
    {
        switch (Kind)
        {
            case JsonValueKind.Number:
                writer.WriteNumber(property, Number);
                break;
            case JsonValueKind.String:
                writer.WriteString(property, Text);
                break;
            default:
                writer.WriteNull(property);
                break;
        }
    }
}

internal static class RpcEnvelope
{
    internal const string CancelMethod = "$/cancel_request";
    internal static readonly JsonDocumentOptions ReadOptions = new() { AllowDuplicateProperties = false };
    internal static readonly JsonElement EmptyParameters = CreateEmptyParameters();

    private static JsonElement CreateEmptyParameters()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    internal static bool ValidParameters(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object or JsonValueKind.Array;

    internal static bool IsVersionTwo(JsonElement frame) =>
        frame.TryGetProperty("jsonrpc", out var version)
        && version.ValueKind == JsonValueKind.String
        && version.ValueEquals("2.0");

    internal static string? GetSessionId(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty("sessionId", out var id)
        && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;

    internal static ReadOnlyMemory<byte> Request(string method, JsonElement parameters, RpcId? id) =>
        Create(writer =>
        {
            if (id is { } requestId)
                requestId.Write(writer, "id");
            writer.WriteString("method", method);
            if (parameters.ValueKind == JsonValueKind.Undefined)
                return;
            writer.WritePropertyName("params");
            parameters.WriteTo(writer);
        });

    internal static ReadOnlyMemory<byte> Cancel(RpcId id) =>
        Create(writer =>
        {
            writer.WriteString("method", CancelMethod);
            writer.WriteStartObject("params");
            id.Write(writer, "requestId");
            writer.WriteEndObject();
        });

    internal static ReadOnlyMemory<byte> Result(RpcId id, JsonElement result) =>
        Create(writer =>
        {
            id.Write(writer, "id");
            if (result.ValueKind == JsonValueKind.Undefined)
            {
                writer.WriteNull("result");
                return;
            }
            writer.WritePropertyName("result");
            result.WriteTo(writer);
        });

    internal static ReadOnlyMemory<byte> Error(RpcId id, int code, string message, JsonElement? data = null) =>
        Create(writer =>
        {
            id.Write(writer, "id");
            writer.WriteStartObject("error");
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            if (data is { ValueKind: not JsonValueKind.Undefined } value)
            {
                writer.WritePropertyName("data");
                value.WriteTo(writer);
            }
            writer.WriteEndObject();
        });

    internal static bool TryReadError(JsonElement value, out AcpRpcException? error)
    {
        if (value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.Number
            && code.TryGetInt32(out var number)
            && value.TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.String)
        {
            error = new AcpRpcException(number, message.GetString()!,
                value.TryGetProperty("data", out var data) ? data : null);
            return true;
        }

        error = null;
        return false;
    }

    private static ReadOnlyMemory<byte> Create(Action<Utf8JsonWriter> write)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            write(writer);
            writer.WriteEndObject();
        }

        return bytes.WrittenMemory;
    }
}
