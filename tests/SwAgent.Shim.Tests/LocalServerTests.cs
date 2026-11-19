using System.Text;
using System.Text.Json;
using SwAgent.Shim.Tests.Support;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The lines the shim answers itself (SPEC/02 §10.2, §10.3; SPEC/01 §11).</summary>
public sealed class LocalServerTests
{
    private const string Initialized = "2025-06-18";

    private static readonly LocalServer Server = new(ShimCatalog.BuiltIn("0.1.0"));

    private static LocalAnswer Handle(string request, string? version = Initialized, BridgeUnavailable? why = null) =>
        Server.Handle(Encoding.UTF8.GetBytes(request), new LocalState(version, why ?? BridgeUnavailable.StartingTimedOut()));

    private static JsonElement Answer(string request, string? version = Initialized, BridgeUnavailable? why = null)
    {
        var bytes = Handle(request, version, why).Answer;
        Assert.NotNull(bytes);
        return Json.Parse(bytes);
    }

    private static int ErrorCode(JsonElement answer) => answer.GetProperty("error").GetProperty("code").GetInt32();

    [Theory]
    [InlineData("2024-11-05")]
    [InlineData("2025-03-26")]
    [InlineData("2025-06-18")]
    [InlineData("2025-11-25")]
    public void Initialize_answers_a_supported_version_as_asked(string version)
    {
        var answer = Handle("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"VERSION","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""".Replace("VERSION", version, StringComparison.Ordinal), version: null);
        Assert.Equal(version, answer.Negotiated);
        Assert.Equal(version, Json.Parse(answer.Answer!).GetProperty("result").GetProperty("protocolVersion").GetString());
    }

    [Theory]
    [InlineData("""{"protocolVersion":"2099-01-01"}""")]
    [InlineData("""{"protocolVersion":"2026-07-28"}""")]
    [InlineData("""{"protocolVersion":5}""")]
    [InlineData("{}")]
    public void Initialize_answers_the_newest_version_otherwise(string parameters)
    {
        var result = Answer($$"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{{parameters}}}""", version: null).GetProperty("result");
        Assert.Equal(McpProtocolVersions.Newest, result.GetProperty("protocolVersion").GetString());
    }

    [Fact]
    public void Initialize_offers_tools_with_list_changed_and_the_product_instructions()
    {
        var answer = Answer("""{"jsonrpc":"2.0","id":"init-1","method":"initialize","params":{"protocolVersion":"2025-06-18"}}""", version: null);
        Assert.Equal("init-1", answer.GetProperty("id").GetString());
        var result = answer.GetProperty("result");
        Assert.Equal("""{"tools":{"listChanged":true}}""", result.GetProperty("capabilities").GetRawText());
        Assert.Equal(ShimCatalog.DefaultServerName, result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("0.1.0", result.GetProperty("serverInfo").GetProperty("version").GetString());
        // Never a "not running" note: the session may well get a bridge (SPEC/02 §10.2).
        Assert.Equal(ShimCatalog.EmbeddedInstructions, result.GetProperty("instructions").GetString());
        Assert.StartsWith("SW-Agent connects you to the SolidWorks", ShimCatalog.EmbeddedInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public void Initialize_answers_from_the_catalog_it_is_given()
    {
        var catalog = ShimCatalog.BuiltIn("0.1.0") with { ServerName = "sw-agent", ServerVersion = "9.9.9", Instructions = "From tools.json." };
        var result = Json.Parse(new LocalServer(catalog).Handle("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""u8, new LocalState(null, BridgeUnavailable.StartingTimedOut())).Answer!).GetProperty("result");
        Assert.Equal("9.9.9", result.GetProperty("serverInfo").GetProperty("version").GetString());
        Assert.Equal("From tools.json.", result.GetProperty("instructions").GetString());
    }

    [Fact]
    public void A_second_initialize_is_refused()
    {
        var answer = Answer("""{"jsonrpc":"2.0","id":2,"method":"initialize","params":{}}""");
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(answer));
        Assert.Null(Handle("""{"jsonrpc":"2.0","id":2,"method":"initialize","params":{}}""").Negotiated);
    }

    [Fact]
    public void Before_initialize_only_ping_and_server_discover_are_answered()
    {
        Assert.Equal("{}", Answer("""{"jsonrpc":"2.0","id":7,"method":"ping"}""", version: null).GetProperty("result").GetRawText());
        Assert.Equal(LocalServer.MethodNotFound, ErrorCode(Answer("""{"jsonrpc":"2.0","id":8,"method":"server/discover"}""", version: null)));
        var list = Answer("""{"jsonrpc":"2.0","id":9,"method":"tools/list"}""", version: null);
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(list));
        Assert.Contains("initialize first", list.GetProperty("error").GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(Answer("""{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"sw_status"}}""", version: null)));
        Assert.Null(Handle("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", version: null).Answer);
    }

    [Fact]
    public void Ping_answers_an_empty_object()
    {
        var answer = Answer("""{"jsonrpc":"2.0","id":7,"method":"ping"}""");
        Assert.Equal(7, answer.GetProperty("id").GetInt32());
        Assert.Equal("{}", answer.GetProperty("result").GetRawText());
    }

    [Fact]
    public void Tools_list_is_the_catalog()
    {
        var result = Answer("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""").GetProperty("result");
        Assert.True(JsonElement.DeepEquals(ToolCatalog.LoadEmbedded().ListResult, result));
    }

    [Fact]
    public void Every_tool_call_gets_the_answer_it_is_given_listed_or_not()
    {
        foreach (var name in ToolCatalog.LoadEmbedded().Names.Append("test_job"))
        {
            var result = Answer("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"NAME","arguments":{}}}""".Replace("NAME", name, StringComparison.Ordinal), why: BridgeUnavailable.QuitFromTray()).GetProperty("result");
            Assert.True(result.GetProperty("isError").GetBoolean());
            var content = Assert.Single(result.GetProperty("content").EnumerateArray());
            Assert.Equal("text", content.GetProperty("type").GetString());
            var body = Json.Parse(content.GetProperty("text").GetString()!);
            Assert.False(body.GetProperty("ok").GetBoolean());
            Assert.Equal("bridge_unavailable: SW-Agent was quit from its tray icon.", body.GetProperty("summary").GetString());
            Assert.Equal("bridge_unavailable", body.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal(BridgeUnavailable.QuitFromTray().Message, body.GetProperty("error").GetProperty("message").GetString());
        }
    }

    [Fact]
    public void A_tool_call_without_a_name_is_invalid_params()
    {
        Assert.Equal(LocalServer.InvalidParams, ErrorCode(Answer("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{}}""")));
        Assert.Equal(LocalServer.InvalidParams, ErrorCode(Answer("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":3}}""")));
    }

    [Theory]
    [InlineData("resources/list")]
    [InlineData("prompts/list")]
    [InlineData("server/discover")]
    [InlineData("logging/setLevel")]
    public void Other_methods_are_not_found(string method)
    {
        var answer = Answer($$"""{"jsonrpc":"2.0","id":9,"method":"{{method}}"}""");
        Assert.Equal(LocalServer.MethodNotFound, ErrorCode(answer));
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
        Assert.Null(Handle(line).Answer);

    [Theory]
    [InlineData("not json", LocalServer.ParseError)]
    [InlineData("{\"jsonrpc\":", LocalServer.ParseError)]
    [InlineData("[]", LocalServer.InvalidRequest)]
    [InlineData("42", LocalServer.InvalidRequest)]
    [InlineData("""{"jsonrpc":"2.0","id":{},"method":"ping"}""", LocalServer.InvalidRequest)]
    [InlineData("""{"jsonrpc":"2.0","id":null,"method":"ping"}""", LocalServer.InvalidRequest)]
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
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(answer));
        Assert.Equal(1, answer.GetProperty("id").GetInt32());
    }

    private static JsonElement[] Batch(string batch, string version)
    {
        var bytes = Handle(batch, version).Answer;
        Assert.NotNull(bytes);
        var root = Json.Parse(bytes);
        Assert.Equal(JsonValueKind.Array, root.ValueKind);
        return [.. root.EnumerateArray()];
    }

    [Fact]
    public void After_2025_03_26_a_batch_gets_an_array_of_the_answers_due()
    {
        var answers = Batch("""
            [{"jsonrpc":"2.0","id":1,"method":"ping"},
             {"jsonrpc":"2.0","method":"notifications/initialized"},
             {"jsonrpc":"2.0","id":"c","method":"tools/call","params":{"name":"sw_status"}},
             {"jsonrpc":"2.0","id":3,"method":"resources/list"},
             42]
            """.ReplaceLineEndings(""), LocalServer.BatchProtocolVersion);

        Assert.Equal(4, answers.Length);
        Assert.Equal(1, answers[0].GetProperty("id").GetInt32());
        Assert.Equal("{}", answers[0].GetProperty("result").GetRawText());
        Assert.Equal("c", answers[1].GetProperty("id").GetString());
        Assert.True(answers[1].GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(LocalServer.MethodNotFound, ErrorCode(answers[2]));
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(answers[3]));
        Assert.Equal(JsonValueKind.Null, answers[3].GetProperty("id").ValueKind);
    }

    [Fact]
    public void A_batch_of_notifications_gets_no_answer() =>
        Assert.Null(Handle("""[{"jsonrpc":"2.0","method":"notifications/initialized"},{"jsonrpc":"2.0","id":1,"result":{}}]""", LocalServer.BatchProtocolVersion).Answer);

    [Fact]
    public void An_empty_batch_is_invalid() =>
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(Answer("[]", LocalServer.BatchProtocolVersion)));

    [Theory]
    [InlineData(null)]
    [InlineData("2024-11-05")]
    [InlineData("2025-06-18")]
    [InlineData("2025-11-25")]
    public void Without_2025_03_26_a_batch_is_invalid(string? version)
    {
        var answer = Answer("""[{"jsonrpc":"2.0","id":1,"method":"ping"}]""", version);
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(answer));
        Assert.Contains("Batches are not supported", answer.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Initialize_inside_a_batch_is_invalid()
    {
        var answers = Batch("""[{"jsonrpc":"2.0","id":5,"method":"initialize","params":{}},{"jsonrpc":"2.0","id":6,"method":"ping"}]""", LocalServer.BatchProtocolVersion);
        Assert.Equal(2, answers.Length);
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(answers[0]));
        Assert.Equal(5, answers[0].GetProperty("id").GetInt32());
        Assert.Equal(6, answers[1].GetProperty("id").GetInt32());
    }

    [Fact]
    public void Text_that_cannot_be_decoded_is_refused_not_thrown()
    {
        // An escaped lone surrogate parses as JSON but cannot be read as a string.
        var surrogate = "\\" + "ud800";
        var method = Answer($$"""{"jsonrpc":"2.0","id":1,"method":"pi{{surrogate}}ng"}""");
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(method));
        Assert.Equal(1, method.GetProperty("id").GetInt32());

        var name = Answer($$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"sw_{{{surrogate}}}status"}}""");
        Assert.Equal(LocalServer.InvalidParams, ErrorCode(name));
        Assert.Equal(2, name.GetProperty("id").GetInt32());

        var id = Answer($$"""{"jsonrpc":"2.0","id":"{{surrogate}}","method":"ping"}""");
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(id));
        Assert.Equal(JsonValueKind.Null, id.GetProperty("id").ValueKind);

        var version = Answer($$$"""{"jsonrpc":"2.0","id":3,"method":"initialize","params":{"protocolVersion":"{{{surrogate}}}"}}""", version: null);
        Assert.Equal(McpProtocolVersions.Newest, version.GetProperty("result").GetProperty("protocolVersion").GetString());

        Assert.Null(Handle($$"""{"jsonrpc":"2.0","method":"{{surrogate}}"}""").Answer);
    }

    [Fact]
    public void Ids_are_echoed_exactly()
    {
        Assert.Equal("1.5", Answer("""{"jsonrpc":"2.0","id":1.5,"method":"ping"}""").GetProperty("id").GetRawText());
        Assert.Equal("\"ü \\\"x\\\"\"", Answer("""{"jsonrpc":"2.0","id":"ü \"x\"","method":"ping"}""").GetProperty("id").GetRawText());
    }

    [Fact]
    public void The_failure_of_a_call_in_flight_at_a_drop_is_bridge_restarted()
    {
        var result = Json.Parse(LocalServer.ToolFailure("\"a\"", BridgeUnavailable.Restarted())).GetProperty("result");
        var body = Json.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal("bridge_restarted", body.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("SW-Agent restarted while this call ran; retry it", body.GetProperty("error").GetProperty("message").GetString());

        var error = Json.Parse(LocalServer.Error("7", LocalServer.InternalError, "gone", "bridge_restarted")).GetProperty("error");
        Assert.Equal(-32603, error.GetProperty("code").GetInt32());
        Assert.Equal("bridge_restarted", error.GetProperty("data").GetProperty("code").GetString());
    }

    [Fact]
    public void List_changed_and_overlong_lines_are_what_the_spec_says()
    {
        Assert.Equal("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""", Encoding.UTF8.GetString(LocalServer.ListChanged()));
        var overlong = Json.Parse(LocalServer.Overlong());
        Assert.Equal(LocalServer.InvalidRequest, ErrorCode(overlong));
        Assert.Equal(JsonValueKind.Null, overlong.GetProperty("id").ValueKind);
    }
}
