using System.Text;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The relay's top-level scan (SPEC/02 §10.1, §16): ids as numbers and strings, responses, notifications, batches.</summary>
public sealed class McpScanTests
{
    private const string Escape = "\\";

    private static ScannedLine Scan(string line) => McpScan.Scan(Encoding.UTF8.GetBytes(line));

    [Fact]
    public void A_request_with_a_number_id()
    {
        var message = Scan("""{"jsonrpc":"2.0","id":42,"method":"tools/call","params":{"name":"sw_status","arguments":{"id":"inner","method":"x"}}}""").Single!;
        Assert.Equal(MessageKind.Request, message.Kind);
        Assert.Equal("tools/call", message.Method);
        Assert.Equal(new McpId("n:42", "42"), message.Id);
    }

    [Fact]
    public void A_request_with_a_string_id_keeps_its_escapes_for_the_answer()
    {
        // The id is a"bé, the é written as a JSON escape.
        var id = "a" + Escape + "\"b" + Escape + "u00e9";
        var message = Scan("{\"method\":\"ping\",\"id\":\"" + id + "\",\"jsonrpc\":\"2.0\"}").Single!;
        Assert.Equal(MessageKind.Request, message.Kind);
        Assert.Equal("s:a\"bé", message.Id!.Key);
        Assert.Equal("\"" + id + "\"", message.Id.Json);
    }

    [Fact]
    public void The_same_id_as_a_string_and_as_a_number_differ() =>
        Assert.NotEqual(Scan("""{"id":1,"result":{}}""").Single!.Id!.Key, Scan("""{"id":"1","result":{}}""").Single!.Id!.Key);

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":7,"result":{"content":[]}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":7,"error":{"code":-1,"message":"m"}}""")]
    public void Responses(string line)
    {
        var message = Scan(line).Single!;
        Assert.Equal(MessageKind.Response, message.Kind);
        Assert.Equal("n:7", message.Id!.Key);
    }

    [Fact]
    public void Notifications()
    {
        var message = Scan("""{"jsonrpc":"2.0","method":"notifications/initialized"}""").Single!;
        Assert.Equal(MessageKind.Notification, message.Kind);
        Assert.Null(message.Id);
    }

    [Theory]
    [InlineData("42")]
    [InlineData("""{"jsonrpc":"2.0","id":null,"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":{},"method":"ping"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":3}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1}""")]
    public void Invalid_messages(string line) => Assert.Equal(MessageKind.Invalid, Scan(line).Single!.Kind);

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"id":1""")]
    [InlineData("""{"id":1} {"id":2}""")]
    public void Lines_that_are_not_one_json_value(string line) => Assert.False(Scan(line).IsJson);

    [Fact]
    public void A_batch_has_one_message_per_element()
    {
        var scanned = Scan("""[{"jsonrpc":"2.0","id":1,"method":"ping"},{"jsonrpc":"2.0","method":"n"},{"id":"r","result":1},5]""");
        Assert.True(scanned.IsBatch);
        Assert.Null(scanned.Single);
        Assert.Equal([MessageKind.Request, MessageKind.Notification, MessageKind.Response, MessageKind.Invalid], scanned.Messages.Select(m => m.Kind));
    }

    [Fact]
    public void A_string_id_with_an_escaped_lone_surrogate_is_not_usable()
    {
        var line = "{\"jsonrpc\":\"2.0\",\"id\":\"" + Escape + "ud800\",\"method\":\"ping\"}";
        Assert.Equal(MessageKind.Invalid, Scan(line).Single!.Kind);
    }

    [Fact]
    public void A_large_line_is_scanned_without_reading_its_values()
    {
        var big = new string('x', 8 * 1024 * 1024);
        var message = Scan($$$"""{"jsonrpc":"2.0","id":3,"result":{"content":[{"type":"text","text":"{{{big}}}"}]}}""").Single!;
        Assert.Equal(MessageKind.Response, message.Kind);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":5,"reason":"r"}}""", "n:5")]
    [InlineData("""{"params":{"reason":{"requestId":1},"requestId":"a\u0062"},"method":"notifications/cancelled","jsonrpc":"2.0"}""", "s:ab")]
    [InlineData("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"reason":"r"}}""", null)]
    [InlineData("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":null}}""", null)]
    [InlineData("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":[5]}""", null)]
    [InlineData("""not json""", null)]
    public void The_request_a_cancellation_names_is_read_from_params(string line, string? key)
    {
        Assert.Equal(key, McpScan.CancelledRequestId(Encoding.UTF8.GetBytes(line))?.Key);
    }
}
