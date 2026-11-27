using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DotHarness.Acp.Protocol;
using V1 = DotHarness.Acp.V1;
using V1Extended = DotHarness.Acp.V1.Experimental;
using V2 = DotHarness.Acp.V2;
using V2Extended = DotHarness.Acp.V2.Experimental;
using Xunit;

namespace DotHarness.Acp.Tests;

public sealed class GeneratedContractTests
{
    [Fact]
    public async Task EmittedCallerAndDispatcherRoundTripAV1Prompt()
    {
        const string payload = """{"sessionId":"s1","prompt":[{"type":"text","text":"read it"}],"_meta":{"trace":{"id":37}}}""";
        var request = Read<V1.PromptRequest>(payload, V1.V1AcpJsonContext.Default);
        var handler = new PromptHandler();
        var wire = new LoopbackWire(new V1.AcpAgentDispatcher(handler));

        var result = await new V1.AcpAgentCaller(wire).SessionPromptAsync(request);

        Assert.Equal("session/prompt", wire.LastMethod);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(payload), wire.LastParameters));
        Assert.NotNull(handler.Received);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>("""{"stopReason":"end_turn"}"""),
            JsonSerializer.SerializeToElement(result, Info<V1.PromptResponse>(V1.V1AcpJsonContext.Default))));
    }

    public static IEnumerable<object[]> WireExamples()
    {
        yield return [typeof(V1Extended.PromptResponse), V1Extended.V1ExperimentalAcpJsonContext.Default,
            """{"stopReason":"end_turn","usage":{"inputTokens":3,"outputTokens":2,"totalTokens":5}}"""];
        yield return [typeof(V2.PromptResponse), V2.V2AcpJsonContext.Default, """{"messageId":"msg1"}"""];
        yield return [typeof(V2Extended.UpdateSessionNotification), V2Extended.V2ExperimentalAcpJsonContext.Default,
            """{"sessionId":"s1","update":{"sessionUpdate":"usage_update","used":9,"size":512}}"""];
    }

    [Theory]
    [MemberData(nameof(WireExamples))]
    public void PreservesProfileSpecificWireShapes(Type type, JsonSerializerContext context, string json)
    {
        var typeInfo = context.GetTypeInfo(type)!;
        var model = JsonSerializer.Deserialize(json, typeInfo);
        Assert.NotNull(model);

        var encoded = JsonSerializer.SerializeToElement(model, typeInfo);

        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(json), encoded), encoded.GetRawText());
    }

    private static T Read<T>(string json, JsonSerializerContext context) => JsonSerializer.Deserialize(json, Info<T>(context))!;

    private static JsonTypeInfo<T> Info<T>(JsonSerializerContext context) => (JsonTypeInfo<T>)context.GetTypeInfo(typeof(T))!;

    private sealed class PromptHandler : V1.IAcpAgentHandler
    {
        public V1.PromptRequest? Received { get; private set; }

        public ValueTask<V1.PromptResponse> SessionPromptAsync(V1.PromptRequest parameters, CancellationToken ct)
        {
            Received = parameters;
            return ValueTask.FromResult(Read<V1.PromptResponse>("""{"stopReason":"end_turn"}""", V1.V1AcpJsonContext.Default));
        }
    }

    private sealed class LoopbackWire(IWireDispatcher peer) : IWireInvoker
    {
        public string? LastMethod { get; private set; }
        public JsonElement LastParameters { get; private set; }

        public Task<JsonElement> RequestAsync(string method, JsonElement parameters, CancellationToken ct)
        {
            LastMethod = method;
            LastParameters = parameters;
            return peer.DispatchRequestAsync(method, parameters, ct).AsTask();
        }

        public Task NotifyAsync(string method, JsonElement parameters, CancellationToken ct) =>
            peer.DispatchNotificationAsync(method, parameters, ct).AsTask();
    }
}
