using System.Text;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>Newline-delimited framing of the stdio transport.</summary>
public sealed class LineReaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<string>> ReadAll(string text, int max = 1024)
    {
        var reader = new LineReader(new MemoryStream(Encoding.UTF8.GetBytes(text)), max);
        var lines = new List<string>();
        while (true)
        {
            var read = await reader.ReadAsync(Ct);
            if (read.Kind == LineKind.End)
                return lines;
            lines.Add(read.Kind == LineKind.Overlong ? "<overlong>" : Encoding.UTF8.GetString(read.Bytes));
        }
    }

    [Fact]
    public async Task Splits_on_newlines_and_drops_a_trailing_cr() =>
        Assert.Equal(["a", "b", "", "c"], await ReadAll("a\nb\r\n\nc\n"));

    [Fact]
    public async Task A_partial_last_line_is_dropped() =>
        Assert.Equal(["a"], await ReadAll("a\nb"));

    [Fact]
    public async Task Empty_stream_has_no_lines() =>
        Assert.Empty(await ReadAll(""));

    [Fact]
    public async Task Overlong_line_is_skipped_and_reading_goes_on() =>
        Assert.Equal(["ok", "<overlong>", "next"], await ReadAll("ok\n" + new string('x', 11) + "\nnext\n" + new string('y', 50), max: 10));

    [Fact]
    public async Task Line_at_the_limit_is_kept() =>
        Assert.Equal([new string('x', 10)], await ReadAll(new string('x', 10) + "\n", max: 10));

    [Fact]
    public async Task A_line_at_the_16_MiB_limit_is_kept_and_one_byte_more_is_overlong()
    {
        var limit = LocalServer.MaxLineBytes;
        var lines = await ReadAll(new string('a', limit) + "\n" + new string('b', limit + 1) + "\nend\n", max: limit);
        Assert.Equal(3, lines.Count);
        Assert.Equal(limit, lines[0].Length);
        Assert.Equal("<overlong>", lines[1]);
        Assert.Equal("end", lines[2]);
    }

    [Fact]
    public async Task Lines_spanning_many_reads_are_joined()
    {
        var long1 = new string('a', 200_000);
        var long2 = new string('b', 150_000);
        Assert.Equal([long1, long2], await ReadAll(long1 + "\n" + long2 + "\n", max: 1_000_000));
    }
}
