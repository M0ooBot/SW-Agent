using System.IO;
using Microsoft.Data.Sqlite;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The package's search index (SPEC/01 §9): an SQLite FTS5 database at
/// <c>&lt;data root&gt;\index\&lt;version&gt;.db</c>, outside the package folder, which stays
/// byte-identical. Built when missing (or unreadable, or from an older index format), into a
/// temporary file that replaces the index only when complete. Each search opens its own read-only
/// connection, so concurrent sessions can search at once.
/// </summary>
internal sealed class KnowledgeIndex : IDisposable
{
    /// <summary>
    /// The index format, kept in <c>PRAGMA user_version</c>. Bump it when the tables or what goes
    /// into them change, so an index built by an older bridge is rebuilt.
    /// </summary>
    internal const int FormatVersion = 1;

    internal const string CreateEntries = "CREATE VIRTUAL TABLE entries USING fts5(id UNINDEXED, title, answers, keywords, api, body)";
    internal const string CreateGotchas = "CREATE VIRTUAL TABLE gotchas USING fts5(number UNINDEXED, title, body)";

    /// <summary>The ranking query and weights of SPEC/01 §9 (they move to the package's <c>search.sql</c> in v2.0.0).</summary>
    internal const string SearchEntriesSql =
        "SELECT id, bm25(entries, 0, 8.0, 6.0, 4.0, 4.0, 1.0) AS r FROM entries WHERE entries MATCH $q ORDER BY r LIMIT $k;";

    /// <summary>
    /// Topic search over the gotchas. SPEC/01 §9 gives no weights for this table; the title weighs
    /// as the entries' title does against their body (8 : 1).
    /// </summary>
    internal const string SearchGotchasSql =
        "SELECT number, bm25(gotchas, 0, 8.0, 1.0) AS r FROM gotchas WHERE gotchas MATCH $q ORDER BY r LIMIT $k;";

    private readonly string _readConnectionString;

    private KnowledgeIndex(string path)
    {
        Path = path;
        _readConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = true,
        }.ToString();
    }

    /// <summary>The index file.</summary>
    public string Path { get; }

    /// <summary>Whether <see cref="OpenOrBuild(string, KnowledgePackage)"/> built the file (rather than finding a current one, or one another process built).</summary>
    public bool Built { get; private init; }

    /// <summary>Opens the index of a package, building it first when it is missing or not current.</summary>
    /// <param name="path">The index file, <c>&lt;data root&gt;\index\&lt;version&gt;.db</c>.</param>
    /// <param name="package">The package it indexes.</param>
    /// <returns>The index.</returns>
    public static KnowledgeIndex OpenOrBuild(string path, KnowledgePackage package) =>
        OpenOrBuild(path, package, static (temp, index) => File.Move(temp, index, overwrite: true));

    /// <summary><see cref="OpenOrBuild(string, KnowledgePackage)"/> with the final move given, so tests can make it fail.</summary>
    /// <param name="path">The index file.</param>
    /// <param name="package">The package it indexes.</param>
    /// <param name="replace">Moves the finished temporary file (first argument) over the index (second).</param>
    /// <returns>The index.</returns>
    internal static KnowledgeIndex OpenOrBuild(string path, KnowledgePackage package, Action<string, string> replace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(replace);
        path = System.IO.Path.GetFullPath(path);
        if (IsCurrent(path, package))
            return new KnowledgeIndex(path);
        var built = Build(path, package, replace);
        return new KnowledgeIndex(path) { Built = built };
    }

    /// <summary>The best-ranked entry ids for a MATCH expression (<see cref="FtsQuery.Build"/>).</summary>
    /// <param name="match">The MATCH expression.</param>
    /// <param name="limit">At most this many.</param>
    /// <returns>Entry ids, best first.</returns>
    public IReadOnlyList<string> SearchEntries(string match, int limit) =>
        Search(SearchEntriesSql, match, limit, r => r.GetString(0));

    /// <summary>The best-ranked gotcha numbers for a MATCH expression.</summary>
    /// <param name="match">The MATCH expression.</param>
    /// <param name="limit">At most this many.</param>
    /// <returns>Gotcha numbers, best first.</returns>
    public IReadOnlyList<int> SearchGotchas(string match, int limit) =>
        Search(SearchGotchasSql, match, limit, r => r.GetInt32(0));

    /// <summary>Closes the pooled connections, so the file can be replaced or deleted.</summary>
    public void Dispose()
    {
        using var connection = new SqliteConnection(_readConnectionString);
        SqliteConnection.ClearPool(connection);
    }

    private List<T> Search<T>(string sql, string match, int limit, Func<SqliteDataReader, T> read)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(match);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        using var connection = new SqliteConnection(_readConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$q", match);
        command.Parameters.AddWithValue("$k", limit);
        using var reader = command.ExecuteReader();
        var results = new List<T>();
        while (reader.Read())
            results.Add(read(reader));
        return results;
    }

    /// <summary>
    /// Whether the file is an index this bridge built for this package: readable, of the current
    /// format, with one row per entry and per gotcha.
    /// </summary>
    private static bool IsCurrent(string path, KnowledgePackage package)
    {
        if (!File.Exists(path))
            return false;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();
        try
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            return Scalar(connection, "PRAGMA user_version") == FormatVersion
                && Scalar(connection, "SELECT count(*) FROM entries") == package.Entries.Count
                && Scalar(connection, "SELECT count(*) FROM gotchas") == package.Gotchas.Count;
        }
        catch (SqliteException)
        {
            // Not a database, a missing table, a locked file: rebuild it.
            return false;
        }
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Builds the index into a temporary file and moves it into place.</summary>
    /// <returns>True when this call's file is the index; false when the move failed but a current index was already there (built by another process).</returns>
    private static bool Build(string path, KnowledgePackage package, Action<string, string> replace)
    {
        var folder = System.IO.Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        SweepTemporaryFiles(folder, System.IO.Path.GetFileName(path));
        var temp = System.IO.Path.Combine(folder, $"{System.IO.Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = temp,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString();
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using var transaction = connection.BeginTransaction();
                Execute(connection, CreateEntries);
                Execute(connection, CreateGotchas);
                InsertEntries(connection, package.Entries);
                InsertGotchas(connection, package.Gotchas);
                Execute(connection, $"PRAGMA user_version = {FormatVersion}");
                transaction.Commit();
            }
            try
            {
                replace(temp, path);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && IsCurrent(path, package))
            {
                // The index is open or being replaced elsewhere, and what is there is current: use it.
                return false;
            }
            return true;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Deletes temporary files an interrupted build of this index left behind; one still in use is left alone.</summary>
    private static void SweepTemporaryFiles(string folder, string indexFileName)
    {
        foreach (var stale in Directory.EnumerateFiles(folder, indexFileName + ".*.tmp"))
        {
            try
            {
                File.Delete(stale);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use by a build still running; it deletes its own file.
            }
        }
    }

    private static void InsertEntries(SqliteConnection connection, IEnumerable<KnowledgeEntry> entries)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO entries (id, title, answers, keywords, api, body) VALUES ($id, $title, $answers, $keywords, $api, $body)";
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var title = command.Parameters.Add("$title", SqliteType.Text);
        var answers = command.Parameters.Add("$answers", SqliteType.Text);
        var keywords = command.Parameters.Add("$keywords", SqliteType.Text);
        var api = command.Parameters.Add("$api", SqliteType.Text);
        var body = command.Parameters.Add("$body", SqliteType.Text);
        foreach (var entry in entries)
        {
            id.Value = entry.Id;
            title.Value = entry.Title;
            answers.Value = entry.Answers;
            keywords.Value = string.Join(' ', entry.Keywords);
            api.Value = string.Join(' ', entry.Api);
            body.Value = Markdown.WithoutFrontMatter(entry.Markdown);
            command.ExecuteNonQuery();
        }
    }

    private static void InsertGotchas(SqliteConnection connection, IEnumerable<Gotcha> gotchas)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO gotchas (number, title, body) VALUES ($number, $title, $body)";
        var number = command.Parameters.Add("$number", SqliteType.Integer);
        var title = command.Parameters.Add("$title", SqliteType.Text);
        var body = command.Parameters.Add("$body", SqliteType.Text);
        foreach (var gotcha in gotchas)
        {
            number.Value = gotcha.Number;
            title.Value = gotcha.Title;
            body.Value = gotcha.Text;
            command.ExecuteNonQuery();
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
