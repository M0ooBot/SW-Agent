using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>The index of SPEC/01 §9 and SPEC/03 §8.3, §13.1: where it goes, its schema, when it is (re)built.</summary>
public sealed class KnowledgeIndexTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly string _packageDir;
    private readonly string _indexPath;
    private readonly KnowledgePackage _package;

    public KnowledgeIndexTests()
    {
        _packageDir = TestPackageBuilder.Standard(TestPaths.FixtureVersion).WriteFolder(Path.Combine(_temp.Path, "skills", TestPaths.FixtureVersion));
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
    public void The_tables_are_the_packages_and_hold_what_SPEC_03_says()
    {
        using (KnowledgeIndex.OpenOrBuild(_indexPath, _package))
        {
        }

        using var connection = Open(_indexPath);
        Assert.Equal(_package.Search.EntriesCreate.TrimEnd(';'), Scalar(connection, "SELECT sql FROM sqlite_master WHERE name = 'entries'"));
        Assert.Equal(_package.Search.GotchasCreate.TrimEnd(';'), Scalar(connection, "SELECT sql FROM sqlite_master WHERE name = 'gotchas'"));
        Assert.Equal((long)KnowledgeIndex.FormatVersion, Scalar(connection, "PRAGMA user_version"));
        Assert.Equal(_package.PackageJsonSha256, Scalar(connection, $"SELECT sha256 FROM {KnowledgeIndex.PackageTable}"));
        Assert.Equal(TestPackageBuilder.Sha256(File.ReadAllBytes(Path.Combine(_packageDir, "package.json"))), _package.PackageJsonSha256);
        Assert.Equal(4L, Scalar(connection, "SELECT count(*) FROM entries"));
        Assert.Equal(6L, Scalar(connection, "SELECT count(*) FROM gotchas"));
        Assert.Equal(
            ["reading-01-read-the-title", "files-01-convert-step", "features-01-fillet", "connect-01-attach"],
            Column(connection, "SELECT id FROM entries ORDER BY rowid"));
        Assert.Equal(["1", "2", "3", "4", "5", "10"], Column(connection, "SELECT number FROM gotchas ORDER BY rowid"));
        Assert.Equal(6L, Scalar(connection, "SELECT count(*) FROM gotchas WHERE typeof(number) = 'integer'"));
        Assert.Equal("Read an open document's title", Scalar(connection, "SELECT title FROM entries WHERE id = 'reading-01-read-the-title'"));
        Assert.Equal("How do I get the title of an open document?", Scalar(connection, "SELECT answers FROM entries WHERE id = 'reading-01-read-the-title'"));
        Assert.Equal("title GetTitle document name", Scalar(connection, "SELECT keywords FROM entries WHERE id = 'reading-01-read-the-title'"));
        Assert.Equal("IModelDoc2.GetTitle", Scalar(connection, "SELECT api FROM entries WHERE id = 'reading-01-read-the-title'"));
        Assert.Equal("\n# Read an open document's title\n\nCall `GetTitle` on the `IModelDoc2`.\n", Scalar(connection, "SELECT body FROM entries WHERE id = 'reading-01-read-the-title'"));
        Assert.Equal("A body's name", Scalar(connection, "SELECT title FROM gotchas WHERE number = 5"));
        Assert.Equal("\n`IBody2.Name` is the body's own name, which a knit selects by.\n", Scalar(connection, "SELECT body FROM gotchas WHERE number = 5"));
    }

    [Fact]
    public void Another_package_of_the_same_version_is_reindexed()
    {
        using (KnowledgeIndex.OpenOrBuild(_indexPath, _package))
        {
        }

        // Same version, same counts, another package.json: the hash tells them apart.
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        builder.Entries[2] = builder.Entries[2] with { Title = "Round the edges with a zigzag" };
        var other = KnowledgePackage.Load(builder.WriteFolder(Path.Combine(_temp.Path, "other")));
        Assert.NotEqual(_package.PackageJsonSha256, other.PackageJsonSha256);

        using (var index = KnowledgeIndex.OpenOrBuild(_indexPath, other))
        {
            Assert.True(index.Built);
            Assert.Equal(["features-01-fillet"], index.SearchEntries(FtsQuery.Build("zigzag")!, 5));
        }

        using var back = KnowledgeIndex.OpenOrBuild(_indexPath, _package);
        Assert.True(back.Built);
        Assert.Empty(back.SearchEntries(FtsQuery.Build("zigzag")!, 5));
    }

    [Fact]
    public void A_same_version_package_with_other_content_gets_its_own_file_beside_an_open_index()
    {
        var dataRoot = new DataRoot(Path.Combine(_temp.Path, "data"));
        using var first = KnowledgeIndex.OpenOrBuild(KnowledgeIndex.PathFor(dataRoot, _package), _package);
        Assert.NotEmpty(first.SearchEntries(FtsQuery.Build("fillet")!, 5)); // a pooled connection holds the file open

        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        builder.Entries[2] = builder.Entries[2] with { Title = "Round the edges with a zigzag" };
        var other = KnowledgePackage.Load(builder.WriteFolder(Path.Combine(_temp.Path, "other")));
        using var second = KnowledgeIndex.OpenOrBuild(KnowledgeIndex.PathFor(dataRoot, other), other);

        Assert.True(second.Built);
        Assert.NotEqual(first.Path, second.Path);
        Assert.Equal($"{TestPaths.FixtureVersion}-{other.PackageJsonSha256[..8]}.db", Path.GetFileName(second.Path));
        Assert.Equal(["features-01-fillet"], second.SearchEntries(FtsQuery.Build("zigzag")!, 5));
        Assert.Empty(first.SearchEntries(FtsQuery.Build("zigzag")!, 5));
    }

    [Fact]
    public void A_version_that_cannot_name_a_file_is_refused()
    {
        var builder = TestPackageBuilder.Standard("2.0.0");
        var dir = builder.WriteFolder(Path.Combine(_temp.Path, "bad"));
        var packageJson = Path.Combine(dir, "package.json");
        File.WriteAllText(packageJson, File.ReadAllText(packageJson).Replace("\"2.0.0\"", "\"2.0.0:x\"", StringComparison.Ordinal));
        var package = KnowledgePackage.Load(dir);

        Assert.Equal(
            "package.json: version '2.0.0:x' cannot name an index file.",
            Assert.Throws<KnowledgePackageException>(() => KnowledgeIndex.PathFor(new DataRoot(_temp.Path), package)).Message);
    }

    [Theory]
    [InlineData("SELECT id FROM entries WHERE entries MATCH $q ORDER BY bm25(entries, 0, 8.0, 6.0, 4.0, 4.0, 1.0), id LIMIT $k;", "SELECT nothing FROM entries WHERE entries MATCH $q LIMIT $k;", "entries.search fails (")]
    [InlineData("SELECT number FROM gotchas WHERE gotchas MATCH $q ORDER BY bm25(gotchas, 0, 8.0, 1.0), number LIMIT $k;", "SELECT number FROM gotchas WHERE gotchas MATCH $q ORDER BY missing LIMIT $k;", "gotchas.search fails (")]
    [InlineData("api, body, tokenize", "api, tokenize", "entries.create does not make the table SPEC/03 §8.3 describes (")]
    [InlineData("CREATE VIRTUAL TABLE gotchas USING fts5(", "CREATE VIRTUAL TABLE gotchas USING nothing(", "gotchas.create does not make the table SPEC/03 §8.3 describes (")]
    [InlineData("SELECT number FROM gotchas WHERE gotchas MATCH $q ORDER BY bm25(gotchas, 0, 8.0, 1.0), number LIMIT $k;", "SELECT title FROM gotchas WHERE gotchas MATCH $q LIMIT $k;", "gotchas.search answers 0, which is not a gotcha number for the words of the title 'The unversioned ProgID can point at the wrong SolidWorks'.")]
    [InlineData("SELECT id FROM entries WHERE entries MATCH $q ORDER BY bm25(entries, 0, 8.0, 6.0, 4.0, 4.0, 1.0), id LIMIT $k;", "SELECT rowid FROM entries WHERE entries MATCH $q LIMIT $k;", "entries.search answers '1', which is not an entry id for the words of the title 'Read an open document's title'.")]
    [InlineData("SELECT id FROM entries WHERE entries MATCH $q ORDER BY bm25(entries, 0, 8.0, 6.0, 4.0, 4.0, 1.0), id LIMIT $k;", "SELECT id FROM entries WHERE entries MATCH $q AND 0 LIMIT $k;", "entries.search answers nothing for the words of the title 'Read an open document's title'.")]
    public void A_broken_search_sql_fails_the_load_naming_its_block(string from, string to, string message)
    {
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        builder.SearchSql = builder.SearchSql.Replace(from, to, StringComparison.Ordinal);
        Assert.NotEqual(TestPackageBuilder.StandardSearchSql, builder.SearchSql);
        var package = KnowledgePackage.Load(builder.WriteFolder(Path.Combine(_temp.Path, "broken")));

        var error = Assert.Throws<KnowledgePackageException>(() => KnowledgeIndex.OpenOrBuild(Path.Combine(_temp.Path, "index", "broken.db"), package));

        Assert.StartsWith("skills/sw-macro-database/search.sql: " + message, error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Combine(_temp.Path, "index"), "*.tmp"));
    }

    [Fact]
    public void Searches_run_the_packages_queries()
    {
        // A package that ranks by id alone: search.sql, not the bridge, decides the order.
        var builder = TestPackageBuilder.Standard(TestPaths.FixtureVersion);
        builder.SearchSql = builder.SearchSql.Replace("ORDER BY bm25(entries, 0, 8.0, 6.0, 4.0, 4.0, 1.0), id", "ORDER BY id", StringComparison.Ordinal);
        var package = KnowledgePackage.Load(builder.WriteFolder(Path.Combine(_temp.Path, "body-first")));

        using var index = KnowledgeIndex.OpenOrBuild(Path.Combine(_temp.Path, "index", "body-first.db"), package);

        Assert.Equal(["files-01-convert-step", "reading-01-read-the-title"], index.SearchEntries(FtsQuery.Build("title")!, 5));
        using var standard = KnowledgeIndex.OpenOrBuild(_indexPath, _package);
        Assert.Equal(["reading-01-read-the-title", "files-01-convert-step"], standard.SearchEntries(FtsQuery.Build("title")!, 5));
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
    [InlineData("PRAGMA user_version = 1")]
    [InlineData("DELETE FROM entries WHERE id = 'features-01-fillet'")]
    [InlineData("DROP TABLE gotchas")]
    [InlineData("UPDATE swagent_package SET sha256 = 'another'")]
    [InlineData("DELETE FROM swagent_package")]
    [InlineData("INSERT INTO swagent_package SELECT sha256 FROM swagent_package")]
    [InlineData("DROP TABLE swagent_package")]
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

    private static List<string> Column(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
            values.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        return values;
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
