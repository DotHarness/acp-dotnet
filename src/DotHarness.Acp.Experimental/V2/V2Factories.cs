using DotHarness.Acp.Protocol;

namespace DotHarness.Acp.V2;

public abstract partial class ContentBlock
{
    public static ContentBlock FromText(string text) => new Text(new TextContent { Text = text });

    public static ContentBlock FromImage(string data, MediaType mimeType, string? uri = null) =>
        new Image(new ImageContent
        {
            Data = data,
            MimeType = mimeType,
            Uri = Optional<string?>.OmitIfNull(uri)
        });
}

public abstract partial class SessionUpdate
{
    public static SessionUpdate FromUserMessage(MessageId messageId, params ContentBlock[] content) =>
        new UserMessage(new V2.UserMessage
        {
            MessageId = messageId,
            Content = content
        });

    public static SessionUpdate FromAgentMessage(MessageId messageId, params ContentBlock[] content) =>
        new AgentMessage(new V2.AgentMessage
        {
            MessageId = messageId,
            Content = content
        });
}
