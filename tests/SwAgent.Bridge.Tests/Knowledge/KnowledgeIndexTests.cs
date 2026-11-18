using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>The index of SPEC/01 §9: where it goes, its schema, when it is (re)built.</summary>
public sealed class KnowledgeIndexTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly string _packageDir;
    private readonly string _indexPath;
    private readonly KnowledgePackage _package;

    public KnowledgeIndexTests()
    {
        _packageDir = Path.Combine(_temp.Path, "skills", TestPaths.FixtureVersion);
        TempFolder.Copy(TestPaths.FixturePackage, _packageDir);
        _indexPath = Path.Combine(_temp.Path, "index", TestPaths.FixtureVersion + ".db");
        _package = KnowledgePackage.Load(_packageDir);
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_missing_index_is_built_outside_the_package_which_stays_byte_identical()
    {
        var before = Snapshot(_packageDir);

        using (var index = KnowledgeIndex.OpenOrBuild(_indexPath, _package))
        {
            Assert.True(index.Built);
            Assert.Equal(_indexPath, index.Path);
            Assert.NotEmpty(index.SearchEntries(FtsQuery.Build("title")!, 5));
        }

        Assert.True(File.Exists(_indexPath));
        Assert.Equal(before, Snapshot(_packageDir));
        Assert.Equal([_indexPath], Directory.GetFiles(Path.GetDirectoryName(_indexPath)!));
    }

    [Fact]
    public void The_tables_are_the_specs()
    {
        using (KnowledgeIndex.OpenOrBuild(_indexPath, _package))
        {
        }

        using var connection = Open(_indexPath);
        Assert.Equal(KnowledgeIndex.CreateEntries, Scalar(connection, "SELECT sql FROM sqlite_master WHERE name = 'entries'"));
        Assert.Equal(KnowledgeIndex.CreateGotchas, Scalar(connection, "SELECT sql FROM sqlite_master WHERE name = 'gotchas'"));
        Assert.Equal((long)KnowledgeIndex.FormatVersion, Scalar(connection, "PRAGMA user_version"));
        Assert.Equal(4L, Scalar(connection, "SELECT count(*) FROM entries"));
        Assert.Equal(6L, Scalar(connection, "SELECT count(*) FROM gotchas"));
        Assert.Equal("title GetTitle document name", Scalar(connection, "SELECT keywords FROM entries WHERE id = 'reading-01-read-the-title'"));
        Assert.Equal("IModelDoc2.GetTitle", Scalar(connection, "SELECT api FROM entries WHERE id = 'reading-01-read-the-title'"));
        Assert.StartsWith("\n# Read an open document's title", (string)Scalar(connection, "SELECT body FROM entries WHERE id = 'reading-01-read-the-title'")!, StringComparison.Ordinal);
    }

    [Fact]
    public void A_current_index_is_reused()
    {
        using (KnowledgeIndex.OpenOrBuild(_indexPath, _package))
        {
        }
        var written = File.GetLastWriteTimeUtc(_indexPath);

        using var again = KnowledgeIndex.OpenOrBuild(_indexPath, _package);

        Assert.False(again.Built);
        Assert.Equal(written, File.GetLastWriteTimeUtc(_indexPath));
    }

    [Theory]
    [InlineData("PRAGMA user_version = 0")]
    [InlineData("DELETE FROM entries WHERE id = 'features-01-fillet'")]
    [InlineData("DROP TABLE gotchas")]
    public void An_index_of_another_format_or_content_is_rebuilt(string damage)
    {
        using (KnowledgeIndex.OpenOrBuild(_indexPath, _package))
        {
        }
        using (var connection = Open(_indexPath, SqliteOpenMode.ReadWrite))
        {
            using var command = connection.CreateCommand();
            command.CommandText = damage;
            command.ExecuteNonQuery();
        }

        using var index = KnowledgeIndex.OpenOrBuild(_indexPath, _package);

        Assert.True(index.Built);
        Assert.Contains("features-01-fillet", index.SearchEntries(FtsQuery.Build("fillet")!, 5));
        Assert.Single(index.SearchGotchas(FtsQuery.Build("metres")!, 5));
    }

    [Fact]
    public void A_file_that_is_not_a_database_is_rebuilt()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_indexPath)!);
        File.WriteAllText(_indexPath, "not a database");

        using var index = KnowledgeIndex.OpenOrBuild(_indexPath, _package);

        Assert.True(index.Built);
        Assert.Equal(["reading-01-read-the-title"], index.SearchEntries(FtsQuery.Build("GetTitle")!, 5));
    }

    [Fact]
    public void Temporary_files_of_an_interrupted_build_are_swept()
    {
        var folder = Path.GetDirectoryName(_indexPath)!;
        Directory.CreateDirectory(folder);
        var stale = Path.Combine(folder, Path.GetFileName(_indexPath) + ".0123456789abcdef0123456789abcdef.tmp");
        var other = Path.Combine(folder, "another-version.db.0123456789abcdef0123456789abcdef.tmp");
        File.WriteAllText(stale, "left by a killed bridge");
        File.WriteAllText(other, "not this index's");

        using (KnowledgeIndex.OpenOrBuild(_indexPath, _package))
        {
        }

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void An_index_file_that_cannot_be_replaced_or_read_is_an_error_and_leaves_no_temporary_file()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_indexPath)!);
        File.WriteAllText(_indexPath, "not a database");

        using (new FileStream(_indexPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = Assert.ThrowsAny<Exception>(() => KnowledgeIndex.OpenOrBuild(_indexPath, _package));
            Assert.True(error is IOException or UnauthorizedAccessException, error.ToString());
        }

        Assert.Equal([_indexPath], Directory.GetFiles(Path.GetDirectoryName(_indexPath)!));
    }

    [Fact]
    public void When_the_move_fails_but_a_current_index_is_there_it_is_used()
    {
        // Another bridge finished the index while this one was building; this one's move then fails.
        var elsewhere = Path.Combine(_temp.Path, "elsewhere.db");
        using (KnowledgeIndex.OpenOrBuild(elsewhere, _package))
        {
        }
        SqliteConnection.ClearAllPools();

        using var index = KnowledgeIndex.OpenOrBuild(_indexPath, _package, (temp, path) =>
        {
            File.Copy(elsewhere, path, overwrite: true);
            throw new IOException("The index is in use by another process.");
        });

        Assert.False(index.Built);
        Assert.Equal(["reading-01-read-the-title"], index.SearchEntries(FtsQuery.Build("GetTitle")!, 5));
        Assert.Equal([_indexPath], Directory.GetFiles(Path.GetDirectoryName(_indexPath)!));
    }

    [Fact]
    public void When_the_move_fails_and_no_current_index_is_there_the_error_stands()
    {
        var error = Assert.Throws<IOException>(() => KnowledgeIndex.OpenOrBuild(_indexPath, _package, (_, _) => throw new IOException("Disk full.")));
        Assert.Equal("Disk full.", error.Message);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_indexPath)!));
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static string[] Snapshot(string folder) =>
        [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(f => Path.GetRelativePath(folder, f) + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))) + " " + File.GetLastWriteTimeUtc(f).Ticks)];
}
