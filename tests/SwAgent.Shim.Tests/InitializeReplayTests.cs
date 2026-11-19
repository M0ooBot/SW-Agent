using System.Text;
using SwAgent.Shim.Tests.Support;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The client's initialize replayed with the shim's id and the answered version (SPEC/02 §10.2).</summary>
public sealed class InitializeReplayTests
{
    [Fact]
    public void Only_the_id_and_the_protocol_version_change()
    {
        const string client = """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2099-01-01","capabilities":{"roots":{"listChanged":true}},"clientInfo":{"name":"claude-code","version":"2.1"}}}""";
        var replay = Json.Parse(InitializeReplay.Rewrite(Encoding.UTF8.GetBytes(client), InitializeReplay.Id(3), "2025-11-25"));
        Assert.Equal("swagent-shim-init-3", replay.GetProperty("id").GetString());
        Assert.Equal("initialize", replay.GetProperty("method").GetString());
        Assert.Equal("2.0", replay.GetProperty("jsonrpc").GetString());
        var parameters = replay.GetProperty("params");
        Assert.Equal("2025-11-25", parameters.GetProperty("protocolVersion").GetString());
        Assert.True(parameters.GetProperty("capabilities").GetProperty("roots").GetProperty("listChanged").GetBoolean());
        Assert.Equal("claude-code", parameters.GetProperty("clientInfo").GetProperty("name").GetString());
    }

    [Fact]
    public void A_missing_protocol_version_is_added()
    {
        var replay = Json.Parse(InitializeReplay.Rewrite("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""u8, InitializeReplay.Id(1), "2025-06-18"));
        Assert.Equal("2025-06-18", replay.GetProperty("params").GetProperty("protocolVersion").GetString());
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":"x","result":{"protocolVersion":"2025-06-18"}}""", true)]
    [InlineData("""{"jsonrpc":"2.0","id":"x","result":{"protocolVersion":"2024-11-05"}}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":"x","error":{"code":-32602,"message":"Unsupported protocol version"}}""", false)]
    [InlineData("""{"jsonrpc":"2.0","id":"x","result":{}}""", false)]
    public void The_bridges_answer_must_name_the_same_version(string answer, bool ok) =>
        Assert.Equal(ok, InitializeReplay.CheckAnswer(Encoding.UTF8.GetBytes(answer), "2025-06-18") is null);
}
