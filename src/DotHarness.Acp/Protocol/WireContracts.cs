using System.Text.Json;

namespace DotHarness.Acp.Protocol;

public interface IWireInvoker
{
    Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken ct);
    Task NotifyAsync(string method, JsonElement parameters, CancellationToken ct);
}

public interface IWireDispatcher
{
    ValueTask<JsonElement> DispatchRequestAsync(string method, JsonElement parameters, CancellationToken ct);
    ValueTask DispatchNotificationAsync(string method, JsonElement parameters, CancellationToken ct);
}

public sealed class UnknownAcpMethodException(string method) : Exception($"Unknown ACP method: {method}")
{
    public string Method { get; } = method;
}
