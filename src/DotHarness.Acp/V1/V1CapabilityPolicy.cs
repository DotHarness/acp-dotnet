using System.Text.Json;
using DotHarness.Acp.Protocol;
using DotHarness.Acp.Rpc;

namespace DotHarness.Acp.V1;

internal sealed class V1CapabilityPolicy(
    Optional<ClientCapabilities> client,
    Optional<AgentCapabilities> agent,
    Func<bool, string, JsonElement, V1CapabilityPolicy.Rejection?>? additional = null)
{
    internal static V1CapabilityPolicy FromInitialize(JsonElement request, JsonElement response) =>
        new(AcpBindingJson.Read<InitializeRequest>(request).ClientCapabilities,
            AcpBindingJson.Read<InitializeResponse>(response).AgentCapabilities);

    internal V1CapabilityPolicy WithAdditionalRules(Func<bool, string, JsonElement, Rejection?> rules) =>
        new(client, agent, rules);

    internal void EnsureAllowed(bool toAgent, string method, JsonElement parameters)
    {
        if (RejectionFor(toAgent, method, parameters) is { } error)
            throw new AcpRpcException(error.Code, error.Message);
    }

    internal bool Allows(bool toAgent, string method, JsonElement parameters) =>
        RejectionFor(toAgent, method, parameters) is null;

    internal Rejection? RejectionFor(bool toAgent, string method, JsonElement parameters) =>
        (toAgent ? AgentRejection(method, parameters) : ClientRejection(method, parameters))
        ?? additional?.Invoke(toAgent, method, parameters);

    private Rejection? AgentRejection(string method, JsonElement parameters)
    {
        var capabilities = Present(agent);
        var session = Present(capabilities?.SessionCapabilities);
        var supported = method switch
        {
            "session/load" => Present(capabilities?.LoadSession),
            "session/list" => Present(session?.List) is not null,
            "session/resume" => Present(session?.Resume) is not null,
            "session/delete" => Present(session?.Delete) is not null,
            "session/close" => Present(session?.Close) is not null,
            "logout" => Present(Present(capabilities?.Auth)?.Logout) is not null,
            _ => true
        };
        if (!supported)
            return Missing("agent", method);

        if (method == "session/prompt" && Property(parameters, "prompt") is { ValueKind: JsonValueKind.Array } prompt)
        {
            var formats = Present(capabilities?.PromptCapabilities);
            foreach (var part in prompt.EnumerateArray())
            {
                var type = StringProperty(part, "type");
                if (type switch
                    {
                        "image" => !Present(formats?.Image),
                        "audio" => !Present(formats?.Audio),
                        "resource" => !Present(formats?.EmbeddedContext),
                        _ => false
                    })
                    return InvalidParameters($"The agent has not advertised '{type}' prompt content.");
            }
        }

        if (method is not ("session/new" or "session/load" or "session/resume"))
            return null;

        if (IsPresent(Property(parameters, "additionalDirectories")) && Present(session?.AdditionalDirectories) is null)
            return InvalidParameters("The agent has not advertised additionalDirectories.");
        if (IsPresent(Property(parameters, "systemPrompt")))
        {
            var systemPrompt = Present(session?.SystemPrompt);
            if (systemPrompt is null)
                return InvalidParameters("The agent has not advertised systemPrompt.");

            if (StringProperty(Property(parameters, "systemPrompt"), "mode") == "override"
                && Present(Present(systemPrompt.Mode)?.Override) is null)
                return InvalidParameters("The agent has not advertised systemPrompt override.");
        }

        if (Property(parameters, "mcpServers") is { ValueKind: JsonValueKind.Array } servers)
        {
            var mcp = Present(capabilities?.McpCapabilities);
            foreach (var server in servers.EnumerateArray())
            {
                var type = StringProperty(server, "type");
                if ((type == "http" && !Present(mcp?.Http)) || (type == "sse" && !Present(mcp?.Sse)))
                    return InvalidParameters($"The agent has not advertised the '{type}' MCP transport.");
            }
        }

        return null;
    }

    private Rejection? ClientRejection(string method, JsonElement parameters)
    {
        var capabilities = Present(client);
        var supported = method switch
        {
            "fs/read_text_file" => Present(Present(capabilities?.Fs)?.ReadTextFile),
            "fs/write_text_file" => Present(Present(capabilities?.Fs)?.WriteTextFile),
            "terminal/create" or "terminal/output" or "terminal/release" or "terminal/wait_for_exit" or "terminal/kill"
                => Present(capabilities?.Terminal),
            "elicitation/complete" => Present(Present(capabilities?.Elicitation)?.Url) is not null,
            _ => true
        };
        if (!supported)
            return Missing("client", method);

        if (method == "elicitation/create")
        {
            var elicitation = Present(capabilities?.Elicitation);
            return StringProperty(parameters, "mode") switch
            {
                "form" when Present(elicitation?.Form) is not null => null,
                "url" when Present(elicitation?.Url) is not null => null,
                _ => InvalidParameters("The client has not advertised the requested elicitation mode.")
            };
        }

        if (method == "session/update")
        {
            var kind = StringProperty(Property(parameters, "update"), "sessionUpdate");
            var session = Present(capabilities?.Session);
            var accepts = kind switch
            {
                "plan_update" or "plan_removed" => Present(capabilities?.Plan) is not null,
                "compaction_update" or "compaction_summary_chunk" => Present(session?.Compaction) is not null,
                "notice" => Present(session?.Notices) is not null,
                "subagent_update" or "session_message" or "session_message_chunk" => Present(capabilities?.Subagents) is not null,
                _ => true
            };
            if (!accepts)
                return InvalidParameters($"The client has not advertised support for '{kind}' updates.");
        }

        return null;
    }

    internal static T? Present<T>(Optional<T> field) => field.HasValue ? field.Value : default;

    internal static T? Present<T>(Optional<T>? field) => field is { } value ? Present(value) : default;

    internal static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    internal static string? StringProperty(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    internal static bool IsPresent(JsonElement value) => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    internal static Rejection Missing(string role, string method) => new(-32601, $"The {role} has not advertised '{method}'.");

    internal static Rejection InvalidParameters(string message) => new(-32602, message);

    internal readonly record struct Rejection(int Code, string Message);
}
