using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Core.Tests;

public sealed class DataRootTests
{
    private const string Sid = "S-1-5-21-1004336348-1177238915-682003330-512";

    [Fact]
    public void Layout_follows_design_section_5()
    {
        var root = new DataRoot(@"C:\Users\me\AppData\Local\SwAgentData\");
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData", root.Root);
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\journal.json", root.LegacyJournalPath);
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\bin\SwAgent.Shim.exe", root.ShimPath);
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\plugin\wsl", root.PluginWslDir);
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\index\2.0.0-2ae9203e.db", root.IndexPath("2.0.0", "2AE9203E9a8231f6178abbec92a13512d7dfa96a440d3667b623d70ec61e7fb0"));
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\logs\timing-2026-11-18.jsonl", root.TimingLogPath(new DateOnly(2026, 11, 18)));

        var job = JobId.Create(DateTimeOffset.FromUnixTimeMilliseconds(1469918176385), new byte[10]);
        Assert.Equal(@"C:\Users\me\AppData\Local\SwAgentData\results\j_01ARYZ6S410000000000000000.json", root.ResultPath(job));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(@"a\b")]
    [InlineData("a:b")]
    public void Package_versions_cannot_escape_their_folder(string version)
    {
        Assert.Throws<ArgumentException>(() => new DataRoot(@"C:\d").SkillsVersionDir(version));
        Assert.Throws<ArgumentException>(() => new DataRoot(@"C:\d").IndexPath(version, "2ae9203e"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("2ae9203")]
    [InlineData("2ae9203g9a82")]
    [InlineData("..\\x\\9a82")]
    public void An_index_needs_8_hex_digits_of_the_package_hash(string sha) =>
        Assert.Throws<ArgumentException>(() => new DataRoot(@"C:\d").IndexPath("2.0.0", sha));

    [Fact]
    public void Data_root_must_be_absolute() =>
        Assert.Throws<ArgumentException>(() => new DataRoot("SwAgentData"));

    [Fact]
    public void Current_user_root_takes_the_instance_suffix()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Equal(Path.Combine(local, "SwAgentData"), DataRoot.ForCurrentUser().Root);
        Assert.Equal(Path.Combine(local, "SwAgentData-smoke1"), DataRoot.ForCurrentUser("smoke1").Root);
        Assert.Null(DataRoot.ForCurrentUser().Instance);
        Assert.Equal("smoke1", DataRoot.ForCurrentUser("smoke1").Instance);
        Assert.Throws<ArgumentException>(() => new DataRoot(@"C:\d", "Smoke1"));
    }

    [Theory]
    [InlineData("smoke")]
    [InlineData("a")]
    [InlineData("test-2")]
    [InlineData("0")]
    public void Valid_instance_names(string name) => Assert.True(InstanceName.IsValid(name));

    [Theory]
    [InlineData("")]
    [InlineData("-x")]
    [InlineData("a b")]
    [InlineData(@"a\b")]
    [InlineData("a.b")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")]
    [InlineData("Smoke")]
    [InlineData("TEST")]
    public void Invalid_instance_names(string name)
    {
        Assert.False(InstanceName.IsValid(name));
        Assert.Throws<ArgumentException>(() => InstanceName.Suffix(name));
    }

    [Fact]
    public void Endpoint_names_follow_the_spec()
    {
        Assert.Equal("SwAgent-" + Sid, Endpoints.AgentPipeName(Sid));
        Assert.Equal("SwAgent-" + Sid + "-smoke", Endpoints.AgentPipeName(Sid, "smoke"));
        Assert.Equal(@"Local\SwAgent.Bridge." + Sid, Endpoints.BridgeMutexName(Sid));
        Assert.Equal(@"Local\SwAgent.Bridge." + Sid + "-smoke", Endpoints.BridgeMutexName(Sid, "smoke"));
        Assert.Matches("^SwAgent-worker-[0-9a-f]{32}$", Endpoints.NewWorkerPipeName());
        Assert.Throws<ArgumentException>(() => Endpoints.AgentPipeName(@"S-1\x"));
        Assert.Throws<ArgumentException>(() => Endpoints.AgentPipeName("me"));
    }
}
