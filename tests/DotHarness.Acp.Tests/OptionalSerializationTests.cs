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

    [Fact]
    public void OmitIfNullOmitsWirePropertyWhileSomeNullSerializesNull()
    {
        var omitted = new OptionalFixture { Value = Optional<int?>.OmitIfNull(null) };
        var explicitNull = new OptionalFixture { Value = Optional.Some<int?>(null) };
        var present = new OptionalFixture { Value = Optional<int?>.OmitIfNull(7) };

        Assert.Equal("{}", JsonSerializer.Serialize(omitted, OptionalFixtureJson.Default.OptionalFixture));
        Assert.Equal("""{"value":null}""", JsonSerializer.Serialize(explicitNull, OptionalFixtureJson.Default.OptionalFixture));
        Assert.Equal("""{"value":7}""", JsonSerializer.Serialize(present, OptionalFixtureJson.Default.OptionalFixture));
        Assert.False(omitted.Value.TryGetValue(out _));
        Assert.True(present.Value.TryGetValue(out var value));
        Assert.Equal(7, value);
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
