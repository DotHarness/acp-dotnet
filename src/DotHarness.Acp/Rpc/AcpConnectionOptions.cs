using System.Text.Json;

namespace DotHarness.Acp.Rpc;

public enum AcpRequestCancellation
{
    LocalWaitOnly,
    NotifyPeer
}

public sealed class AcpConnectionOptions
{
    public bool FenceV1PromptReplies { get; init; }
    public bool AllowNullRequestIds { get; init; } = true;

    /// <summary>Admits mixed incoming calls in wire order for dispatchers that synchronously enqueue them.</summary>
    public bool OrderHandlerAdmission { get; init; }
    public Action<Exception>? NotificationError { get; init; }
}

public sealed class AcpRpcException : Exception
{
    public AcpRpcException(int code, string message, JsonElement? errorData = null)
        : base(message)
    {
        Code = code;
        ErrorData = errorData is { ValueKind: not JsonValueKind.Undefined } data ? data.Clone() : null;
    }

    public int Code { get; }
    public JsonElement? ErrorData { get; }
}
