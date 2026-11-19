using Microsoft.Data.Sqlite;
using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

public sealed class FtsQueryTests
{
    [Fact]
    public void Tokens_are_quoted_with_a_prefix_star_and_joined_with_OR() =>
        Assert.Equal("\"get\"* OR \"the\"* OR \"title\"*", FtsQuery.Build("get the title"));

    [Fact]
    public void Underscores_and_dots_separate_tokens() =>
        Assert.Equal(["IModelDoc2", "GetTitle", "x", "y"], FtsQuery.Tokenize("IModelDoc2.GetTitle_x__y."));

    [Fact]
    public void Punctuation_and_whitespace_separate_tokens() =>
        Assert.Equal(["it", "s", "a", "b", "c", "d"], FtsQuery.Tokenize("it's a-b\t(c)\r\n\"d\""));

    [Fact]
    public void Operators_stay_plain_words() =>
        Assert.Equal("\"NOT\"* OR \"this\"* OR \"AND\"* OR \"OR\"* OR \"NEAR\"*", FtsQuery.Build("NOT this AND OR NEAR"));

    [Theory]
    [InlineData("")]
    [InlineData("   \t\n")]
    [InlineData("?!.,_-*\"()")]
    [InlineData("\"\"")]
    public void Text_without_tokens_builds_no_query(string text)
    {
        Assert.Empty(FtsQuery.Tokenize(text));
        Assert.Null(FtsQuery.Build(text));
    }

    [Fact]
    public void Repeated_tokens_are_dropped_ignoring_ASCII_case() =>
        Assert.Equal("\"Title\"* OR \"get\"* OR \"the\"*", FtsQuery.Build("Title get the title TITLE the"));

    /// <summary>
    /// SPEC/03 §8.4: only A–Z fold to a–z when tokens are compared; every other character compares as
    /// it is, so Python and C# drop exactly the same tokens (no culture or Unicode case tables).
    /// </summary>
    [Theory]
    [InlineData("stra\u00dfe STRASSE strasse", "\"stra\u00dfe\"* OR \"STRASSE\"*")]
    [InlineData("\u0130stanbul istanbul ISTANBUL", "\"\u0130stanbul\"* OR \"istanbul\"*")]
    [InlineData("\u01c4 \u01c5 \u01c6", "\"\u01c4\"* OR \"\u01c5\"* OR \"\u01c6\"*")]
    [InlineData("\u00c9clair \u00e9clair \u00c9CLAIR", "\"\u00c9clair\"* OR \"\u00e9clair\"*")]
    [InlineData("\ufb01le FILE file", "\"\ufb01le\"* OR \"FILE\"*")]
    [InlineData("K \u212a k", "\"K\"* OR \"\u212a\"*")]
    public void Only_ASCII_letters_fold_when_dropping_repeats(string text, string expected) =>
        Assert.Equal(expected, FtsQuery.Build(text));

    [Fact]
    public void Ascii_lower_casing_leaves_everything_else_alone() =>
        Assert.Equal("az\u00c0\u0130[@`{", FtsQuery.AsciiLower("AZ\u00c0\u0130[@`{"));

    [Fact]
    public void A_quote_inside_a_token_is_doubled() =>
        Assert.Equal("\"a\"\"b\"*", FtsQuery.Quote("a\"b"));

    [Fact]
    public void Letters_of_any_script_and_combining_marks_stay_in_one_token() =>
        Assert.Equal(["na\u00efve", "cafe\u0301", "\u4e2d\u6587", "x\u00b2", "\u216b"], FtsQuery.Tokenize("na\u00efve cafe\u0301 \u4e2d\u6587, x\u00b2 \u216b"));

    [Fact]
    public void Symbols_and_emoji_separate_tokens() =>
        Assert.Equal(["a", "b", "c"], FtsQuery.Tokenize("a\u2192b\U0001F600c"));

    /// <summary>
    /// The tokens are the ones SQLite's unicode61 tokenizer finds: each token is exactly one FTS5
    /// token, and together they are the same sequence FTS5 makes of the whole text.
    /// </summary>
    [Theory]
    [InlineData("How do I get the title of an open document?")]
    [InlineData("IModelDoc2.GetTitle_x / ISldWorks::RevisionNumber() = \"34.0.0\"")]
    [InlineData("`SaveAs(path.STEP, 0, 1 \\| 2, null, out, out)` -> swSaveAsOptions_Copy")]
    [InlineData("Na\u00efve caf\u00e9, d\u00e9j\u00e0 vu, \u00c5ngstr\u00f6m, stra\u00dfe, cafe\u0301")]
    [InlineData("\u4e2d\u6587 \u30c6\u30b9\u30c8 \ud55c\uad6d\uc5b4 x\u00b2 \u00bd \u216b")]
    [InlineData("tabs\tand\r\nnewlines, emoji \U0001F600 and symbols \u2192 \u00a9 \u00b1 \u00a755")]
    [InlineData("0x80010105 -2147417851 1e-7 3.14")]
    public void Tokens_match_the_unicode61_tokenizer(string text)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, "CREATE VIRTUAL TABLE t USING fts5(x)");
        Execute(connection, "CREATE VIRTUAL TABLE v USING fts5vocab(t, 'instance')");

        var expected = Fts5Tokens(connection, text);
        var oursThroughFts5 = FtsQuery.Tokenize(text).Select(t => Fts5Tokens(connection, t)).ToList();

        Assert.All(oursThroughFts5, terms => Assert.Single(terms));
        Assert.Equal(expected, oursThroughFts5.Select(t => t[0]));
    }

    [Fact]
    public void A_built_query_is_valid_FTS5_syntax_whatever_the_text()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, "CREATE VIRTUAL TABLE t USING fts5(x)");
        Execute(connection, "INSERT INTO t VALUES ('near and or not title')");
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM t WHERE t MATCH $q";
        command.Parameters.AddWithValue("$q", FtsQuery.Build("NEAR(\"x\" AND OR NOT * ^title: {x} -y +z"));
        Assert.Equal(1L, command.ExecuteScalar());
    }

    private static List<string> Fts5Tokens(SqliteConnection connection, string text)
    {
        Execute(connection, "DELETE FROM t");
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO t VALUES ($x)";
            insert.Parameters.AddWithValue("$x", text);
            insert.ExecuteNonQuery();
        }
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT term FROM v ORDER BY offset";
        using var reader = query.ExecuteReader();
        var terms = new List<string>();
        while (reader.Read())
            terms.Add(reader.GetString(0));
        return terms;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
