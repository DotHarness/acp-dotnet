using System.Text.Json;
using static DotHarness.Acp.V1.V1CapabilityPolicy;
using Rejection = DotHarness.Acp.V1.V1CapabilityPolicy.Rejection;

namespace DotHarness.Acp.V1.Experimental;

internal static class V1ExperimentalCapabilityPolicy
{
    internal static V1CapabilityPolicy FromInitialize(JsonElement request, JsonElement response)
    {
        var client = Present(AcpBindingJson.Read<InitializeRequest>(request).ClientCapabilities);
        var agent = Present(AcpBindingJson.Read<InitializeResponse>(response).AgentCapabilities);
        var basePolicy = V1CapabilityPolicy.FromInitialize(request, response);
        return basePolicy.WithAdditionalRules((toAgent, method, parameters) =>
            Check(basePolicy, client, agent, toAgent, method, parameters));
    }

    private static Rejection? Check(V1CapabilityPolicy basePolicy, ClientCapabilities? client, AgentCapabilities? agent,
        bool toAgent, string method, JsonElement parameters)
    {
        var session = Present(agent?.SessionCapabilities);
        var authStatus = Present(Present(agent?.Auth)?.Status) is not null;
        var mcpAcp = Present(Present(agent?.McpCapabilities)?.Acp);

        if (method == "mcp/message")
        {
            if (!mcpAcp)
                return Missing("agent", method);
            if (!toAgent && IsPresent(Property(parameters, "toolCallId")) && !IsPresent(Property(parameters, "sessionId")))
                return InvalidParameters("A toolCallId on mcp/message requires a sessionId.");
            return null;
        }

        if (!toAgent)
        {
            if (method == "auth/status_update" && !authStatus)
                return Missing("agent", method);
            return method == "session/update" ? CheckSessionUpdate(client, parameters) : null;
        }

        var advertised = method switch
        {
            "providers/list" or "providers/set" or "providers/disable" => Present(agent?.Providers) is not null,
            "session/fork" => Present(session?.Fork) is not null,
            "session/archive" or "session/unarchive" => Present(session?.Archive) is not null,
            "session/status" => Present(session?.Status) is not null,
            "session/options" => Present(session?.Options) is not null,
            "session/set_title" => Present(session?.Title) is not null,
            "auth/status" => authStatus,
            _ => true
        };

        if (!advertised)
            return Missing("agent", method);
        if (method == "session/options" && IsPresent(Property(parameters, "sessionId"))
            && !Present(agent?.LoadSession) && Present(session?.Resume) is null)
            return InvalidParameters("A sessionId on session/options requires session/load or session/resume.");

        if (method is not ("session/new" or "session/load" or "session/resume" or "session/fork"))
            return null;

        if (method == "session/fork" && basePolicy.RejectionFor(toAgent: true, "session/new", parameters) is { } setupError)
            return setupError;
        var options = Property(parameters, "configOptions");
        if (IsPresent(options) && Present(session?.Options) is null)
            return InvalidParameters("The agent has not advertised initial configOptions.");
        if (options.ValueKind == JsonValueKind.Array)
        {
            var optionIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var option in options.EnumerateArray())
            {
                if (StringProperty(option, "configId") is { } id && !optionIds.Add(id))
                    return InvalidParameters("Duplicate configId in initial configOptions.");
            }
        }
        if (!mcpAcp && Property(parameters, "mcpServers") is { ValueKind: JsonValueKind.Array } servers)
        {
            foreach (var server in servers.EnumerateArray())
            {
                if (StringProperty(server, "type") == "acp")
                    return InvalidParameters("The agent has not advertised the 'acp' MCP transport.");
            }
        }

        return null;
    }

    private static Rejection? CheckSessionUpdate(ClientCapabilities? client, JsonElement parameters)
    {
        var session = Present(client?.Session);
        return StringProperty(Property(parameters, "update"), "sessionUpdate") switch
        {
            "prompt_suggestions_update" when Present(session?.PromptSuggestions) is null
                => InvalidParameters("The client has not advertised support for prompt suggestions."),
            "cursor_update" when Present(session?.Cursors) is null
                => InvalidParameters("The client has not advertised support for session cursors."),
            _ => null
        };
    }
}
