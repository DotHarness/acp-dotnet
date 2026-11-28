using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DotHarness.Acp.Protocol;

namespace DotHarness.Acp.Rpc;

public sealed class AcpExtensionRouter : IWireDispatcher
{
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, ValueTask<JsonElement>>> _requests =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, ValueTask>> _notifications =
        new(StringComparer.Ordinal);
    private Func<string, JsonElement, CancellationToken, ValueTask<JsonElement>>? _fallbackRequest;
    private Func<string, JsonElement, CancellationToken, ValueTask>? _fallbackNotification;

    public AcpExtensionRouter OnRequest(
        string method,
        Func<JsonElement, CancellationToken, ValueTask<JsonElement>> handler)
    {
        ValidateExtensionMethod(method);
        ArgumentNullException.ThrowIfNull(handler);
        _requests[method] = handler;
        return this;
    }

    public AcpExtensionRouter OnRequest<TParams, TResult>(
        string method,
        JsonTypeInfo<TParams> paramsTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo,
        Func<TParams, CancellationToken, ValueTask<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(paramsTypeInfo);
        ArgumentNullException.ThrowIfNull(resultTypeInfo);
        ArgumentNullException.ThrowIfNull(handler);
        return OnRequest(method, async (parameters, ct) =>
        {
            var decoded = parameters.ValueKind == JsonValueKind.Undefined
                ? throw new JsonException($"Extension method '{method}' requires parameters.")
                : parameters.Deserialize(paramsTypeInfo)
                  ?? throw new JsonException($"Extension method '{method}' received null parameters.");
            var result = await handler(decoded, ct).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(result, resultTypeInfo);
        });
    }

    public AcpExtensionRouter OnNotification(
        string method,
        Func<JsonElement, CancellationToken, ValueTask> handler)
    {
        ValidateExtensionMethod(method);
        ArgumentNullException.ThrowIfNull(handler);
        _notifications[method] = handler;
        return this;
    }

    public AcpExtensionRouter OnNotification<TParams>(
        string method,
        JsonTypeInfo<TParams> paramsTypeInfo,
        Func<TParams, CancellationToken, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(paramsTypeInfo);
        ArgumentNullException.ThrowIfNull(handler);
        return OnNotification(method, (parameters, ct) =>
        {
            var decoded = parameters.ValueKind == JsonValueKind.Undefined
                ? throw new JsonException($"Extension notification '{method}' requires parameters.")
                : parameters.Deserialize(paramsTypeInfo)
                  ?? throw new JsonException($"Extension notification '{method}' received null parameters.");
            return handler(decoded, ct);
        });
    }

    public AcpExtensionRouter OnFallbackRequest(
        Func<string, JsonElement, CancellationToken, ValueTask<JsonElement>> handler)
    {
        _fallbackRequest = handler ?? throw new ArgumentNullException(nameof(handler));
        return this;
    }

    public AcpExtensionRouter OnFallbackNotification(
        Func<string, JsonElement, CancellationToken, ValueTask> handler)
    {
        _fallbackNotification = handler ?? throw new ArgumentNullException(nameof(handler));
        return this;
    }

    public ValueTask<JsonElement> DispatchRequestAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        if (_requests.TryGetValue(method, out var handler))
            return handler(parameters, ct);
        if (_fallbackRequest is { } fallback)
            return fallback(method, parameters, ct);
        throw new UnknownAcpMethodException(method);
    }

    public ValueTask DispatchNotificationAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        if (_notifications.TryGetValue(method, out var handler))
            return handler(parameters, ct);
        if (_fallbackNotification is { } fallback)
            return fallback(method, parameters, ct);
        return ValueTask.CompletedTask;
    }

    private static void ValidateExtensionMethod(string method)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (!method.StartsWith('_'))
            throw new ArgumentException("ACP custom extension methods must begin with '_'.", nameof(method));
    }
}
