using System.Text.Json;
using System.Text.Json.Serialization;
using DotHarness.Acp.Protocol;
using Xunit;

namespace DotHarness.Acp.Tests;

public sealed class OptionalSerializationTests
{
    [Theory]
    [InlineData("{}", false, null)]
    [InlineData("{\"value\":null}", true, null)]
    [InlineData("{\"value\":0}", true, 0)]
    public void RoundTripsOmittedNullAndZeroSeparately(string json, bool present, int? expected)
    {
        var model = JsonSerializer.Deserialize<OptionalFixture>(json, OptionalFixtureJson.Default.OptionalFixture)!;

        Assert.Equal(present, model.Value.HasValue);
        if (present)
            Assert.Equal(expected, model.Value.Value);
        Assert.Equal(json, JsonSerializer.Serialize(model, OptionalFixtureJson.Default.OptionalFixture));
    }
}

internal sealed class OptionalFixture
{
    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Optional<int?> Value { get; init; }
}

[JsonSerializable(typeof(OptionalFixture))]
[JsonSerializable(typeof(int?))]
internal sealed partial class OptionalFixtureJson : JsonSerializerContext;
