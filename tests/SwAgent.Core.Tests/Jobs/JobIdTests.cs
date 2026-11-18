using System.Text.Json;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Core.Tests.Jobs;

public sealed class JobIdTests
{
    [Fact]
    public void New_ids_are_j_plus_a_ulid_and_unique()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => JobId.New()).ToList();
        Assert.All(ids, id => Assert.Matches("^j_[0-7][0-9A-HJKMNP-TV-Z]{25}$", id.Value));
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void Known_ulid_encoding()
    {
        // ULID spec: time 1469918176385 ms with all-zero randomness is 01ARYZ6S41 followed by zeros.
        var id = JobId.Create(DateTimeOffset.FromUnixTimeMilliseconds(1469918176385), new byte[10]);
        Assert.Equal("j_01ARYZ6S410000000000000000", id.Value);

        var allOnes = JobId.Create(DateTimeOffset.FromUnixTimeMilliseconds(1469918176385), Enumerable.Repeat((byte)0xFF, 10).ToArray());
        Assert.Equal("j_01ARYZ6S41ZZZZZZZZZZZZZZZZ", allOnes.Value);
    }

    [Fact]
    public void Ids_sort_by_creation_time_and_carry_it()
    {
        var t1 = new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMilliseconds(1);
        var a = JobId.Create(t1, Enumerable.Repeat((byte)0xFF, 10).ToArray());
        var b = JobId.Create(t2, new byte[10]);
        Assert.True(string.CompareOrdinal(a.Value, b.Value) < 0);
        Assert.Equal(t1, a.Timestamp);
        Assert.Equal(t2, b.Timestamp);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("01ARYZ6S410000000000000000")]
    [InlineData("j_01ARYZ6S41000000000000000")]
    [InlineData("j_01ARYZ6S4100000000000000000")]
    [InlineData("j_81ARYZ6S410000000000000000")]
    [InlineData("j_01ARYZ6S41000000000000000U")]
    [InlineData("j_01aryz6s410000000000000000")]
    [InlineData("J_01ARYZ6S410000000000000000")]
    public void Malformed_ids_are_refused(string? text)
    {
        Assert.False(JobId.TryParse(text, out _));
        if (text is not null)
            Assert.Throws<FormatException>(() => JobId.Parse(text));
    }

    [Fact]
    public void Parse_round_trips_and_ids_compare_by_value()
    {
        var id = JobId.New();
        Assert.Equal(id, JobId.Parse(id.Value));
        Assert.Equal(id.Value, id.ToString());
    }

    [Fact]
    public void Json_is_the_string()
    {
        var id = JobId.Create(DateTimeOffset.FromUnixTimeMilliseconds(1469918176385), new byte[10]);
        var options = new JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
        Assert.Equal("\"j_01ARYZ6S410000000000000000\"", JsonSerializer.Serialize(id, options));
        Assert.Equal(id, JsonSerializer.Deserialize<JobId>("\"j_01ARYZ6S410000000000000000\"", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<JobId>("\"j_bad\"", options));
    }

    [Fact]
    public void Default_id_has_no_value()
    {
        Assert.Throws<InvalidOperationException>(() => default(JobId).Value);
        Assert.Equal(string.Empty, default(JobId).ToString());
    }
}
