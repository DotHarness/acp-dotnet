using System.Buffers;
using System.Text.Json;
using DotHarness.Acp.Rpc;

namespace DotHarness.Acp.V2;

internal sealed class V2CapabilityPolicy(JsonElement client, JsonElement agent, JsonElement authMethods, bool experimental)
{
    internal static V2CapabilityPolicy FromInitialize(JsonElement request, JsonElement response, bool experimental) =>
        new(Snapshot(request, "capabilities"), Snapshot(response, "capabilities"), Snapshot(response, "authMethods"), experimental);

    internal void EnsureAllowed(bool toAgent, string method, JsonElement parameters)
    {
        if (RejectionFor(toAgent, method, parameters) is { } error)
            throw new AcpRpcException(error.Code, error.Message);
    }

    internal bool Allows(bool toAgent, string method, JsonElement parameters) =>
        RejectionFor(toAgent, method, parameters) is null;

    internal JsonElement ApplyIncomingAgentRules(string method, JsonElement parameters)
    {
        if (method is not ("session/new" or "session/resume")
            || Supports(Property(agent, "session"), "additionalDirectories")
            || parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("additionalDirectories", out _))
            return parameters;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in parameters.EnumerateObject())
                if (!property.NameEquals("additionalDirectories"))
                    property.WriteTo(writer);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private Rejection? RejectionFor(bool toAgent, string method, JsonElement parameters)
    {
        var session = Property(agent, "session");
        if (method == "mcp/message")
            return experimental && Supports(Property(session, "mcp"), "acp") ? null : Missing("session.mcp.acp", method);

        return toAgent
            ? AgentRejection(method, parameters, session)
            : ClientRejection(method, parameters, session);
    }

    private Rejection? AgentRejection(string method, JsonElement parameters, JsonElement session)
    {
        if (method is "auth/login" or "auth/logout")
        {
            if (authMethods.ValueKind != JsonValueKind.Array || authMethods.GetArrayLength() == 0)
                return Missing("authMethods", method);

            if (method == "auth/login"
                && (StringProperty(parameters, "methodId") is not { } id
                    || !authMethods.EnumerateArray().Any(entry =>
                        StringProperty(entry, "type") == "agent" && StringProperty(entry, "methodId") == id)))
                return Invalid("Authentication method is not advertised for auth/login.");

            return null;
        }

        if (method == "auth/status")
            return experimental && Supports(Property(agent, "auth"), "status") ? null : Missing("auth.status", method);
        if (method is "providers/list" or "providers/set" or "providers/disable")
            return experimental && Supports(agent, "providers") ? null : Missing("providers", method);

        if (method is not ("session/new" or "session/resume" or "session/list" or "session/close"
            or "session/prompt" or "session/cancel" or "session/set_config_option" or "session/delete"
            or "session/fork" or "session/archive" or "session/unarchive" or "session/options"
            or "session/status" or "session/set_title"))
            return null;

        if (session.ValueKind != JsonValueKind.Object)
            return Missing("session", method);

        var capability = method switch
        {
            "session/delete" => "delete",
            "session/fork" => "fork",
            "session/archive" or "session/unarchive" => "archive",
            "session/status" => "status",
            "session/options" => "options",
            "session/set_title" => "title",
            _ => null
        };
        if (capability is not null && ((!experimental && capability != "delete") || !Supports(session, capability)))
            return Missing($"session.{capability}", method);

        if (method == "session/list" && IsPresent(Property(parameters, "archived"))
            && (!experimental || !Supports(session, "archive")))
            return Invalid("The archived filter requires session.archive.");

        if (method == "session/prompt")
            return PromptRejection(Property(parameters, "prompt"), Property(session, "prompt"), allowSkills: experimental);

        return method is "session/new" or "session/resume" or "session/fork" or "session/options"
            ? SessionSetupRejection(parameters, session)
            : null;
    }

    private Rejection? SessionSetupRejection(JsonElement parameters, JsonElement session)
    {
        if (IsPresent(Property(parameters, "additionalDirectories")) && !Supports(session, "additionalDirectories"))
            return Invalid("Additional directories require session.additionalDirectories.");

        if (Property(parameters, "systemPrompt") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } prompt)
        {
            var capability = Property(session, "systemPrompt");
            if (capability.ValueKind != JsonValueKind.Object)
                return Invalid("System prompts require session.systemPrompt.");
            if (StringProperty(prompt, "mode") is not "append"
                && !(StringProperty(prompt, "mode") == "override" && Supports(Property(capability, "mode"), "override")))
                return Invalid("The system prompt mode is not advertised.");
            if (Property(prompt, "content") is not { ValueKind: JsonValueKind.Array } content
                || content.GetArrayLength() == 0
                || content.EnumerateArray().Any(block => StringProperty(block, "type") != "text"))
                return Invalid("A system prompt requires nonempty text content.");
        }

        if (IsPresent(Property(parameters, "configOptions")))
        {
            if (!experimental || !Supports(session, "options"))
                return Invalid("Initial config option values require session.options.");
            if (HasDuplicate(Property(parameters, "configOptions"), "configId"))
                return Invalid("Initial config option IDs must be unique.");
        }

        if (Property(parameters, "mcpServers") is { ValueKind: JsonValueKind.Array } servers)
        {
            if (HasDuplicate(servers, "name"))
                return Invalid("MCP server names must be unique.");

            var mcp = Property(session, "mcp");
            foreach (var server in servers.EnumerateArray())
            {
                var transport = StringProperty(server, "type");
                if (transport switch
                    {
                        "stdio" => !Supports(mcp, "stdio"),
                        "http" => !Supports(mcp, "http"),
                        "acp" => !experimental || !Supports(mcp, "acp"),
                        _ => true
                    })
                    return Invalid("The MCP server transport is not advertised.");
            }
        }

        return null;
    }

    private Rejection? ClientRejection(string method, JsonElement parameters, JsonElement session)
    {
        if (method == "auth/status_update")
            return experimental && Supports(Property(agent, "auth"), "status") ? null : Missing("auth.status", method);

        if (method is "elicitation/create" or "elicitation/complete")
        {
            var elicitation = Property(client, "elicitation");
            if (elicitation.ValueKind != JsonValueKind.Object)
                return Missing("elicitation", method);

            var mode = method == "elicitation/create" ? StringProperty(parameters, "mode") : "url";
            return mode is "form" or "url" && Supports(elicitation, mode)
                ? null : Invalid("The requested elicitation mode is not advertised.");
        }

        if (method is not ("session/update" or "session/request_permission"))
            return null;
        if (session.ValueKind != JsonValueKind.Object)
            return Missing("session", method);

        var update = Property(parameters, "update");
        var clientSession = Property(client, "session");
        var prompt = Property(session, "prompt");
        switch (StringProperty(update, "sessionUpdate"))
        {
            case "prompt_suggestions_update":
                var suggestions = Property(clientSession, "promptSuggestions");
                if (!experimental || suggestions.ValueKind != JsonValueKind.Object)
                    return Missing("session.promptSuggestions", method);
                if (Property(update, "suggestions") is { ValueKind: JsonValueKind.Array } entries)
                {
                    foreach (var entry in entries.EnumerateArray())
                    {
                        var content = Property(entry, "prompt");
                        if (PromptRejection(content, suggestions, allowSkills: false) is { } error)
                            return error;
                        if (PromptRejection(content, prompt, allowSkills: false) is { } unsupported)
                            return unsupported;
                    }
                }
                break;
            case "available_commands_update":
                if (Property(update, "availableCommands") is { ValueKind: JsonValueKind.Array } commands
                    && commands.EnumerateArray().Any(command => StringProperty(command, "type") == "skill")
                    && (!experimental || !Supports(Property(clientSession, "commands"), "skill") || !Supports(prompt, "skill")))
                    return Invalid("Skill commands require the client's session.commands.skill and agent's session.prompt.skill.");
                break;
        }

        return null;
    }

    private static Rejection? PromptRejection(JsonElement content, JsonElement capability, bool allowSkills)
    {
        if (content.ValueKind != JsonValueKind.Array)
            return null;

        var skill = Property(capability, "skill");
        var index = 0;
        foreach (var block in content.EnumerateArray())
        {
            if (StringProperty(block, "type") switch
                {
                    "text" or "resource_link" => false,
                    "image" => !Supports(capability, "image"),
                    "audio" => !Supports(capability, "audio"),
                    "resource" => !Supports(capability, "embeddedContext"),
                    "skill" => !allowSkills || skill.ValueKind != JsonValueKind.Object || (index != 0 && !Supports(skill, "inline")),
                    _ => true
                })
                return Invalid("The prompt contains content not allowed by the advertised capabilities.");
            index++;
        }

        return null;
    }

    private static bool HasDuplicate(JsonElement entries, string name)
    {
        if (entries.ValueKind != JsonValueKind.Array)
            return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return entries.EnumerateArray().Any(entry => StringProperty(entry, name) is { } value && !seen.Add(value));
    }

    private static JsonElement Snapshot(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: not JsonValueKind.Undefined } value ? value.Clone() : default;

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? StringProperty(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool Supports(JsonElement element, string name) =>
        Property(element, name).ValueKind == JsonValueKind.Object;

    private static bool IsPresent(JsonElement element) =>
        element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static Rejection Missing(string capability, string method) => new(-32601, $"{method} requires {capability}.");

    private static Rejection Invalid(string message) => new(-32602, message);

    private readonly record struct Rejection(int Code, string Message);
}
