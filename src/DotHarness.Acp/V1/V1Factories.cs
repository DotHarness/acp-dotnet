using DotHarness.Acp.Protocol;

namespace DotHarness.Acp.V1;

public abstract partial class ContentBlock
{
    public static ContentBlock FromText(string text) => new Text(new TextContent { Text = text });

    public static ContentBlock FromImage(string data, string mimeType, string? uri = null) =>
        new Image(new ImageContent
        {
            Data = data,
            MimeType = mimeType,
            Uri = Optional<string?>.OmitIfNull(uri)
        });

    public static ContentBlock FromAudio(string data, string mimeType) =>
        new Audio(new AudioContent { Data = data, MimeType = mimeType });

    public static ContentBlock FromResourceLink(
        string uri,
        string name,
        string? description = null,
        string? mimeType = null,
        string? title = null,
        long? size = null) =>
        new ResourceLink(new V1.ResourceLink
        {
            Uri = uri,
            Name = name,
            Description = Optional<string?>.OmitIfNull(description),
            MimeType = Optional<string?>.OmitIfNull(mimeType),
            Title = Optional<string?>.OmitIfNull(title),
            Size = Optional<long?>.OmitIfNull(size)
        });

    public static ContentBlock FromTextResource(string uri, string text, string? mimeType = null) =>
        new Resource(new EmbeddedResource
        {
            Resource = new TextResourceContents
            {
                Uri = uri,
                Text = text,
                MimeType = Optional<string?>.OmitIfNull(mimeType)
            }
        });

    public static ContentBlock FromBlobResource(string uri, string blob, string? mimeType = null) =>
        new Resource(new EmbeddedResource
        {
            Resource = new BlobResourceContents
            {
                Uri = uri,
                Blob = blob,
                MimeType = Optional<string?>.OmitIfNull(mimeType)
            }
        });
}

public abstract partial class ToolCallContent
{
    public static ToolCallContent FromContent(ContentBlock content) =>
        new Content(new V1.Content { ContentValue = content });

    public static ToolCallContent FromText(string text) => FromContent(ContentBlock.FromText(text));

    public static ToolCallContent FromDiff(string path, string newText, string? oldText = null) =>
        new Diff(new V1.Diff
        {
            Path = path,
            NewText = newText,
            OldText = Optional<string?>.OmitIfNull(oldText)
        });

    public static ToolCallContent FromTerminal(TerminalId terminalId) =>
        new Terminal(new V1.Terminal { TerminalId = terminalId });
}

public abstract partial class SessionUpdate
{
    public static SessionUpdate FromUserMessage(ContentBlock content) =>
        new UserMessageChunk(new ContentChunk { Content = content });

    public static SessionUpdate FromUserMessage(string text) => FromUserMessage(ContentBlock.FromText(text));

    public static SessionUpdate FromAgentMessage(ContentBlock content) =>
        new AgentMessageChunk(new ContentChunk { Content = content });

    public static SessionUpdate FromAgentMessage(string text) => FromAgentMessage(ContentBlock.FromText(text));

    public static SessionUpdate FromAgentThought(ContentBlock content) =>
        new AgentThoughtChunk(new ContentChunk { Content = content });

    public static SessionUpdate FromAgentThought(string text) => FromAgentThought(ContentBlock.FromText(text));

    public static SessionUpdate FromAvailableCommands(AvailableCommand[] commands) =>
        new AvailableCommandsUpdate(new V1.AvailableCommandsUpdate { AvailableCommands = commands });

    public static SessionUpdate FromCurrentMode(SessionModeId modeId) =>
        new CurrentModeUpdate(new V1.CurrentModeUpdate { CurrentModeId = modeId });

    public static SessionUpdate FromConfigOptions(SessionConfigOption[] configOptions) =>
        new ConfigOptionUpdate(new V1.ConfigOptionUpdate { ConfigOptions = configOptions });

    public static SessionUpdate FromPlan(PlanEntry[] entries) =>
        new Plan(new V1.Plan { Entries = entries });
}

public abstract partial class RequestPermissionOutcome
{
    public static RequestPermissionOutcome FromCancelled() => new Cancelled();

    public static RequestPermissionOutcome FromSelected(PermissionOptionId optionId) =>
        new Selected(new SelectedPermissionOutcome { OptionId = optionId });
}
