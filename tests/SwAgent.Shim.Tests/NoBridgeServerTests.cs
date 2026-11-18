using System.Text;
using System.Text.Json;
using SwAgent.Shim.Tests.Support;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The no-bridge MCP server (SPEC/01 §11, §14 item 8).</summary>
public sealed class NoBridgeServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ToolCatalog Tools = ToolCatalog.LoadEmbedded();

    private static NoBridgeServer Server(BridgeUnavailable? why = null) =>
        new(Tools, why ?? BridgeUnavailable.NotRunning(), "0.1.0");

    private static JsonElement Answer(string request, BridgeUnavailable? why = null)
    {
        var bytes = Server(why).Handle(Encoding.UTF8.GetBytes(request));
        Assert.NotNull(bytes);
        Assert.DoesNotContain((byte)'\n', bytes);
        using var document = JsonDocument.Parse(bytes);
        var answer = document.RootElement.Clone();
        Assert.Equal("2.0", answer.GetProperty("jsonrpc").GetString());
        return answer;
    }

    private static int ErrorCode(JsonElement answer) => answer.GetProperty("error").GetProperty("code").GetInt32();

    [Theory]
    [InlineData("2024-11-05")]
    [InlineData("2025-03-26")]
    [InlineData("2025-06-18")]
    [InlineData("2025-11-25")]
    public void Initialize_answers_a_supported_version_as_asked(string version)
    {
        var result = Answer("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"VERSION","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""".Replace("VERSION", version, StringComparison.Ordinal)).GetProperty("result");
        Assert.Equal(version, result.GetProperty("protocolVersion").GetString());
    }

    [Theory]
    [InlineData("""{"protocolVersion":"2099-01-01"}""")]
    [InlineData("""{"protocolVersion":"2026-07-28"}""")]
    [InlineData("""{"protocolVersion":5}""")]
    [InlineData("{}")]
    public void Initialize_answers_the_newest_version_otherwise(string parameters)
    {
        var result = Answer($$"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{{parameters}}}""").GetProperty("result");
        Assert.Equal(McpProtocolVersions.Newest, result.GetProperty("protocolVersion").GetString());
    }

    [Fact]
    public void Initialize_offers_tools_only_and_says_sw_agent_is_not_running()
    {
        var answer = Answer("""{"jsonrpc":"2.0","id":"init-1","method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        Assert.Equal("init-1", answer.GetProperty("id").GetString());
        var result = answer.GetProperty("result");
        Assert.Equal("""{"tools":{}}""", result.GetProperty("capabilities").GetRawText());
        Assert.Equal(NoBridgeServer.ServerName, result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("0.1.0", result.GetProperty("serverInfo").GetProperty("version").GetString());
        Assert.Equal("SW-Agent is not running. Start it, then /mcp → reconnect.", result.GetProperty("instructions").GetString());
    }

    [Fact]
    public void Ping_answers_an_empty_object()
    {
        var answer = Answer("""{"jsonrpc":"2.0","id":7,"method":"ping"}""");
        Assert.Equal(7, answer.GetProperty("id").GetInt32());
        Assert.Equal("{}", answer.GetProperty("result").GetRawText());
    }

    [Fact]
    public void Tools_list_is_the_embedded_list()
    {
        var result = Answer("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""").GetProperty("result");
        Assert.True(JsonElement.DeepEquals(Tools.ListResult, result));
    }

    [Fact]
    public void Every_listed_tool_answers_bridge_unavailable()
    {
        foreach (var name in Tools.Names)
        {
            var result = Answer("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"NAME","arguments":{}}}""".Replace("NAME", name, StringComparison.Ordinal)).GetProperty("result");
            Assert.True(result.GetProperty("isError").GetBoolean());
            var content = Assert.Single(result.GetProperty("content").EnumerateArray());
            Assert.Equal("text", content.GetProperty("type").GetString());

            using var text = JsonDocument.Parse(content.GetProperty("text").GetString()!);
            var body = text.RootElement;
            Assert.False(body.GetProperty("ok").GetBoolean());
            Assert.Equal("bridge_unavailable: SW-Agent is not running.", body.GetProperty("summary").GetString());
            Assert.Equal("bridge_unavailable", body.GetProperty("error").GetProperty("code").GetString());
            Assert.Contains("not running", body.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_refusal_reason_reaches_the_tool_result_and_the_instructions()
    {
        var why = BridgeUnavailable.Refused("this session's shim is older than the bridge; restart the agent session");
        var init = Answer("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", why).GetProperty("result");
        Assert.Contains("older than the bridge", init.GetProperty("instructions").GetString(), StringComparison.Ordinal);

        var call = Answer("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"db_search","arguments":{"query":"x"}}}""", why).GetProperty("result");
        using var text = JsonDocument.Parse(call.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal("bridge_unavailable: The SW-Agent bridge refused this session.", text.RootElement.GetProperty("summary").GetString());
        Assert.Contains("older than the bridge", text.RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_tool_is_invalid_params()
    {
        var answer = Answer("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"sw_delete_everything"}}""");
        Assert.Equal(NoBridgeServer.InvalidParams, ErrorCode(answer));
        Assert.Contains("sw_delete_everything", answer.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(NoBridgeServer.InvalidParams, ErrorCode(Answer("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{}}""")));
    }

    [Theory]
    [InlineData("resources/list")]
    [InlineData("prompts/list")]
    [InlineData("server/discover")]
    [InlineData("logging/setLevel")]
    public void Other_methods_are_not_found(string method)
    {
        var answer = Answer($$"""{"jsonrpc":"2.0","id":9,"method":"{{method}}"}""");
        Assert.Equal(NoBridgeServer.MethodNotFound, ErrorCode(answer));
        Assert.Equal(9, answer.GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}""")]
    [InlineData("""{"jsonrpc":"2.0","method":"tools/list"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"result":{}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":1,"message":"x"}}""")]
    [InlineData("")]
    [InlineData("   ")]
    public void Notifications_responses_and_blank_lines_get_no_answer(string line) =>
        Assert.Null(Server().Handle(Encoding.UTF8.GetBytes(line)));

    [Theory]
    [InlineData("not json", NoBridgeServer.ParseError)]
    [InlineData("{\"jsonrpc\":", NoBridgeServer.ParseError)]
    [InlineData("[]", NoBridgeServer.InvalidRequest)]
    [InlineData("42", NoBridgeServer.InvalidRequest)]
    [InlineData("""{"jsonrpc":"2.0","id":{},"method":"ping"}""", NoBridgeServer.InvalidRequest)]
    [InlineData("""{"jsonrpc":"2.0","id":null,"method":"ping"}""", NoBridgeServer.InvalidRequest)]
    public void Malformed_messages_without_a_usable_id_get_an_error_with_a_null_id(string line, int code)
    {
        var answer = Answer(line);
        Assert.Equal(code, ErrorCode(answer));
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("id").ValueKind);
    }

    [Theory]
    [InlineData("""{"id":1,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"1.0","id":1,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":3}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1}""")]
    public void Requests_that_are_not_json_rpc_2_are_invalid_and_keep_their_id(string line)
    {
        var answer = Answer(line);
        Assert.Equal(NoBridgeServer.InvalidRequest, ErrorCode(answer));
        Assert.Equal(1, answer.GetProperty("id").GetInt32());
    }

    private static JsonElement[] Batch(NoBridgeServer server, string batch)
    {
        var bytes = server.Handle(Encoding.UTF8.GetBytes(batch));
        Assert.NotNull(bytes);
        using var document = JsonDocument.Parse(bytes);
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);
        return [.. document.RootElement.EnumerateArray().Select(e => e.Clone())];
    }

    private static NoBridgeServer Initialized(string version)
    {
        var server = Server();
        Assert.NotNull(server.Handle(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"VERSION"}}""".Replace("VERSION", version, StringComparison.Ordinal))));
        return server;
    }

    [Fact]
    public void After_2025_03_26_a_batch_gets_an_array_of_the_answers_due()
    {
        var server = Initialized(NoBridgeServer.BatchProtocolVersion);
        var answers = Batch(server, """
            [{"jsonrpc":"2.0","id":1,"method":"ping"},
             {"jsonrpc":"2.0","method":"notifications/initialized"},
             {"jsonrpc":"2.0","id":"c","method":"tools/call","params":{"name":"sw_status"}},
             {"jsonrpc":"2.0","id":3,"method":"resources/list"},
             42]
            """.ReplaceLineEndings(""));

        Assert.Equal(4, answers.Length);
        Assert.Equal(1, answers[0].GetProperty("id").GetInt32());
        Assert.Equal("{}", answers[0].GetProperty("result").GetRawText());
        Assert.Equal("c", answers[1].GetProperty("id").GetString());
        Assert.True(answers[1].GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(NoBridgeServer.MethodNotFound, ErrorCode(answers[2]));
        Assert.Equal(NoBridgeServer.InvalidRequest, ErrorCode(answers[3]));
        Assert.Equal(JsonValueKind.Null, answers[3].GetProperty("id").ValueKind);
    }

    [Fact]
    public void A_batch_of_notifications_gets_no_answer() =>
        Assert.Null(Initialized(NoBridgeServer.BatchProtocolVersion).Handle(
            Encoding.UTF8.GetBytes("""[{"jsonrpc":"2.0","method":"notifications/initialized"},{"jsonrpc":"2.0","id":1,"result":{}}]""")));

    [Fact]
    public void An_empty_batch_is_invalid()
    {
        var answer = Initialized(NoBridgeServer.BatchProtocolVersion).Handle("[]"u8);
        using var document = JsonDocument.Parse(answer!);
        Assert.Equal(NoBridgeServer.InvalidRequest, document.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2024-11-05")]
    [InlineData("2025-06-18")]
    [InlineData("2025-11-25")]
    public void Without_2025_03_26_a_batch_is_invalid(string? version)
    {
        var server = version is null ? Server() : Initialized(version);
        using var document = JsonDocument.Parse(server.Handle("""[{"jsonrpc":"2.0","id":1,"method":"ping"}]"""u8)!);
        Assert.Equal(NoBridgeServer.InvalidRequest, document.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("Batches are not supported", document.RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Initialize_inside_a_batch_is_invalid()
    {
        var answers = Batch(Initialized(NoBridgeServer.BatchProtocolVersion), """[{"jsonrpc":"2.0","id":5,"method":"initialize","params":{}},{"jsonrpc":"2.0","id":6,"method":"ping"}]""");
        Assert.Equal(2, answers.Length);
        Assert.Equal(NoBridgeServer.InvalidRequest, ErrorCode(answers[0]));
        Assert.Equal(5, answers[0].GetProperty("id").GetInt32());
        Assert.Equal(6, answers[1].GetProperty("id").GetInt32());
    }

    [Fact]
    public void Text_that_cannot_be_decoded_is_refused_not_thrown()
    {
        // A lone surrogate escape parses as JSON but cannot be read as a string.
        var method = Answer("""{"jsonrpc":"2.0","id":1,"method":"pi\ud800ng"}""");
        Assert.Equal(NoBridgeServer.InvalidRequest, ErrorCode(method));
        Assert.Equal(1, method.GetProperty("id").GetInt32());

        var name = Answer("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"sw_\ud800status"}}""");
        Assert.Equal(NoBridgeServer.InvalidParams, ErrorCode(name));
        Assert.Equal(2, name.GetProperty("id").GetInt32());

        var id = Answer("""{"jsonrpc":"2.0","id":"\ud800","method":"ping"}""");
        Assert.Equal(NoBridgeServer.InvalidRequest, ErrorCode(id));
        Assert.Equal(JsonValueKind.Null, id.GetProperty("id").ValueKind);

        var version = Answer("""{"jsonrpc":"2.0","id":3,"method":"initialize","params":{"protocolVersion":"\ud800"}}""");
        Assert.Equal(McpProtocolVersions.Newest, version.GetProperty("result").GetProperty("protocolVersion").GetString());

        Assert.Null(Server().Handle(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"\ud800"}""")));
    }

    [Fact]
    public void Ids_are_echoed_exactly()
    {
        Assert.Equal("1.5", Answer("""{"jsonrpc":"2.0","id":1.5,"method":"ping"}""").GetProperty("id").GetRawText());
        Assert.Equal("\"ü \\\"x\\\"\"", Answer("""{"jsonrpc":"2.0","id":"ü \"x\"","method":"ping"}""").GetProperty("id").GetRawText());
    }

    [Fact]
    public async Task Run_answers_each_request_on_its_own_line_and_returns_at_the_end_of_input()
    {
        const string input = """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"ping"}
            """;
        using var output = new MemoryStream();
        await Server().RunAsync(new MemoryStream(Encoding.UTF8.GetBytes(input)), output, Ct);

        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.Equal("", lines[3]);
        Assert.Equal([1, 2, 3], lines[..3].Select(l => JsonDocument.Parse(l).RootElement.GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task Run_returns_when_the_agent_side_breaks()
    {
        var (agentIn, shimIn) = ChannelStream.CreatePair();
        var (shimOut, agentOut) = ChannelStream.CreatePair();
        agentOut.CloseInput();
        var run = Server().RunAsync(shimIn, shimOut, Ct);
        await agentIn.WriteAsync(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}\n"), Ct);
        await run;

        (agentIn, shimIn) = ChannelStream.CreatePair();
        agentIn.Break();
        await Server().RunAsync(shimIn, new MemoryStream(), Ct);
    }

    [Fact]
    public async Task Run_answers_an_overlong_line_with_invalid_request_and_goes_on()
    {
        var input = "{\"x\":\"" + new string('a', NoBridgeServer.MaxLineBytes) + "\"}\n" + """{"jsonrpc":"2.0","id":3,"method":"ping"}""" + "\n";
        using var output = new MemoryStream();
        await Server().RunAsync(new MemoryStream(Encoding.UTF8.GetBytes(input)), output, Ct);

        var lines = Encoding.UTF8.GetString(output.ToArray()).TrimEnd('\n').Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal(NoBridgeServer.InvalidRequest, JsonDocument.Parse(lines[0]).RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(3, JsonDocument.Parse(lines[1]).RootElement.GetProperty("id").GetInt32());
    }
}
