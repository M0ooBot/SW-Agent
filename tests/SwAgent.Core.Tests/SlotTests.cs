using System.Text.Json;
using Xunit;

namespace SwAgent.Core.Tests;

/// <summary>Instance slots (SPEC/02 §3.1) and the Phase B data-root paths (SPEC/02 §4.1, §7.1, §11.3, §11.6).</summary>
public sealed class SlotTests
{
    private static readonly DataRoot Root = new(@"C:\Users\me\AppData\Local\SwAgentData");

    [Fact]
    public void Phase_b_paths_follow_design_section_5()
    {
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\journal", Root.JournalDir);
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\journal\user.json", Root.JournalPath(SlotId.User));
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\journal\test-2.json", Root.JournalPath(SlotId.Test(2)));
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\inflight", Root.InflightDir);
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\inflight\user.json", Root.InflightPath(SlotId.User));
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\quit-by-user.json", Root.QuitByUserPath);
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\start-failed.json", Root.StartFailedPath);
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\journal.json", Root.LegacyJournalPath);
        Assert.Throws<ArgumentException>(() => Root.JournalPath(default));
    }

    [Theory]
    [InlineData("user", false)]
    [InlineData("study", false)]
    [InlineData("test-1", true)]
    [InlineData("test-12", true)]
    public void Slot_names_round_trip(string name, bool isTest)
    {
        var slot = SlotId.Parse(name);
        Assert.Equal(name, slot.Value);
        Assert.Equal(name, slot.ToString());
        Assert.Equal(isTest, slot.IsTest);
        Assert.Equal(slot, JsonSerializer.Deserialize<SlotId>(JsonSerializer.Serialize(slot)));
        Assert.Equal($"\"{name}\"", JsonSerializer.Serialize(slot));
    }

    [Theory]
    [InlineData("")]
    [InlineData("User")]
    [InlineData("Study")]
    [InlineData("test-")]
    [InlineData("test-0")]
    [InlineData("test-01")]
    [InlineData("test--1")]
    [InlineData("test-1x")]
    [InlineData("test-99999999999")]
    [InlineData(null)]
    public void Other_names_are_not_slots(string? name)
    {
        Assert.False(SlotId.TryParse(name, out _));
        if (name is not null)
            Assert.Throws<FormatException>(() => SlotId.Parse(name));
    }

    [Fact]
    public void Slots_compare_by_name()
    {
        Assert.Equal(SlotId.User, SlotId.Parse("user"));
        Assert.Equal(SlotId.Study, SlotId.Parse("study"));
        Assert.NotEqual(SlotId.Study, SlotId.User);
        Assert.NotEqual(SlotId.Study, SlotId.Test(1));
        Assert.Equal(SlotId.Test(3), SlotId.Parse("test-3"));
        Assert.NotEqual(SlotId.User, SlotId.Test(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => SlotId.Test(0));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SlotId>("\"nope\""));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SlotId>("1"));
    }
}
