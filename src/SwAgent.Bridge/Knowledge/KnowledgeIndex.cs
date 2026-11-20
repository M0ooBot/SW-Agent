using System.IO;
using Microsoft.Data.Sqlite;
using SwAgent.Core;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// The package's search index (SPEC/01 §9, SPEC/03 §8.3, §13.1): an SQLite FTS5 database at
/// <c>&lt;data root&gt;\index\&lt;version&gt;-&lt;sha8&gt;.db</c> (<see cref="PathFor"/>), outside the
/// package folder, which stays byte-identical. The name carries the first 8 hex digits of the
/// package's <c>package.json</c> SHA-256, so a same-version package with other content gets its own
/// file and never a rebuild over an index still open; the full hash is in a one-row table checked on
/// open. Its tables and ranking queries are the package's <c>search.sql</c>, and both queries are run
/// once on open, so a broken one fails the load rather than the first lookup. Built when missing,
/// unreadable, of an older index format or of another package, into a temporary file that replaces
/// the index only when complete. Each search opens its own read-only connection, so concurrent
/// sessions can search at once.
/// </summary>
internal sealed class KnowledgeIndex : IDisposable
{
    /// <summary>
    /// The index format, kept in <c>PRAGMA user_version</c>. Bump it when the tables or what goes
    /// into them change, so an index built by an older bridge is rebuilt.
    /// </summary>
    internal const int FormatVersion = 2;

    /// <summary>The one-row table holding the indexed package's <c>package.json</c> SHA-256.</summary>
    internal const string PackageTable = "swagent_package";

    private readonly string _readConnectionString;
    private readonly string _searchEntriesSql;
    private readonly string _searchGotchasSql;

    private KnowledgeIndex(string path, KnowledgePackage package)
    {
        Path = path;
        _searchEntriesSql = package.Search.EntriesSearch;
        _searchGotchasSql = package.Search.GotchasSearch;
        _readConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = true,
        }.ToString();
    }

    /// <summary>The index file.</summary>
    public string Path { get; }

    /// <summary>The index file of a package under a data root: <see cref="DataRoot.IndexPath"/> (SPEC/03 §13.1).</summary>
    /// <param name="dataRoot">The data root.</param>
    /// <param name="package">The package.</param>
    /// <returns>The file path.</returns>
    /// <exception cref="KnowledgePackageException">The package version cannot name a file.</exception>
    public static string PathFor(DataRoot dataRoot, KnowledgePackage package)
    {
        ArgumentNullException.ThrowIfNull(dataRoot);
        ArgumentNullException.ThrowIfNull(package);
        try
        {
            return dataRoot.IndexPath(package.Version, package.PackageJsonSha256);
        }
        catch (ArgumentException ex)
        {
            throw new KnowledgePackageException($"package.json: version '{package.Version}' cannot name an index file.", ex);
        }
    }

    /// <summary>Whether <see cref="OpenOrBuild(string, KnowledgePackage)"/> built the file (rather than finding a current one, or one another process built).</summary>
    public bool Built { get; private init; }

    /// <summary>Opens the index of a package, building it first when it is missing or not current.</summary>
    /// <param name="path">The index file, <see cref="PathFor"/>.</param>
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
        var index = IsCurrent(path, package)
            ? new KnowledgeIndex(path, package)
            : new KnowledgeIndex(path, package) { Built = Build(path, package, replace) };
        try
        {
            index.Probe(package);
        }
        catch
        {
            index.Dispose();
            throw;
        }
        return index;
    }

    /// <summary>
    /// Runs both of the package's search statements once with the words of the first entry's and the
    /// first gotcha's title, reading their column as the tools do, so a statement that fails, finds
    /// nothing for words that are there, or selects something other than entry ids or gotcha numbers
    /// (SQLite converts types quietly) fails here, not at every lookup (SPEC/03 §13.3 step 6).
    /// </summary>
    /// <exception cref="KnowledgePackageException">A search statement fails or answers wrongly.</exception>
    private void Probe(KnowledgePackage package)
    {
        if (package.Entries.Count > 0)
        {
            var title = package.Entries[0].Title;
            ProbeOne(SearchSql.EntriesSearchBlock, title, () => SearchEntries(FtsQuery.Build(title) ?? "\"a\"*", 1),
                id => package.FindEntry(id) is not null ? null : $"'{id}', which is not an entry id");
        }
        if (package.Gotchas.Count > 0)
        {
            var title = package.Gotchas[0].Title;
            ProbeOne(SearchSql.GotchasSearchBlock, title, () => SearchGotchas(FtsQuery.Build(title) ?? "\"a\"*", 1),
                number => package.Gotchas.Any(g => g.Number == number) ? null : $"{number}, which is not a gotcha number");
        }
    }

    /// <summary>Runs one probe: the search must succeed and its first row must name a known item (<paramref name="wrong"/> says why not, or null).</summary>
    private static void ProbeOne<T>(string block, string title, Func<IReadOnlyList<T>> search, Func<T, string?> wrong)
    {
        IReadOnlyList<T> found;
        try
        {
            found = search();
        }
        catch (Exception ex) when ((ex is SqliteException sqlite && IsStatementError(sqlite)) || ex is InvalidCastException or FormatException or OverflowException)
        {
            throw new KnowledgePackageException($"{KnowledgePackage.SkillFolder}/search.sql: {block} fails ({ex.Message}).", ex);
        }
        var problem = found.Count == 0 ? "nothing" : wrong(found[0]);
        if (problem is not null)
            throw new KnowledgePackageException($"{KnowledgePackage.SkillFolder}/search.sql: {block} answers {problem} for the words of the title '{title}'.");
    }

    /// <summary>The best-ranked entry ids for a MATCH expression (<see cref="FtsQuery.Build"/>), by the package's <c>entries.search</c>.</summary>
    /// <param name="match">The MATCH expression.</param>
    /// <param name="limit">At most this many.</param>
    /// <returns>Entry ids, best first.</returns>
    public IReadOnlyList<string> SearchEntries(string match, int limit) =>
        Search(_searchEntriesSql, match, limit, r => r.GetString(0));

    /// <summary>The best-ranked gotcha numbers for a MATCH expression, by the package's <c>gotchas.search</c>.</summary>
    /// <param name="match">The MATCH expression.</param>
    /// <param name="limit">At most this many.</param>
    /// <returns>Gotcha numbers, best first.</returns>
    public IReadOnlyList<int> SearchGotchas(string match, int limit) =>
        Search(_searchGotchasSql, match, limit, r => r.GetInt32(0));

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
    /// format, recording this package's <c>package.json</c> hash, with one row per entry and per gotcha.
    /// </summary>
    private static bool IsCurrent(string path, KnowledgePackage package)
    {
        try
        {
            _ = File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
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
                && Text(connection, $"SELECT sha256 FROM {PackageTable}") == package.PackageJsonSha256
                && Scalar(connection, $"SELECT count(*) FROM {PackageTable}") == 1
                && Scalar(connection, "SELECT count(*) FROM entries") == package.Entries.Count
                && Scalar(connection, "SELECT count(*) FROM gotchas") == package.Gotchas.Count;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 1 or 11 or 26)
        {
            // A missing table, a corrupt database, or a file that is not a database: rebuild it.
            return false;
        }
        catch (SqliteException ex)
        {
            throw new IOException($"The knowledge index at {path} cannot be read: {ex.Message}", ex);
        }
    }

    private static string? Text(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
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
                FromSearchSql(SearchSql.EntriesCreateBlock, () =>
                {
                    Execute(connection, package.Search.EntriesCreate);
                    InsertEntries(connection, package.Entries);
                });
                FromSearchSql(SearchSql.GotchasCreateBlock, () =>
                {
                    Execute(connection, package.Search.GotchasCreate);
                    InsertGotchas(connection, package.Gotchas);
                });
                Execute(connection, $"CREATE TABLE {PackageTable} (sha256 TEXT NOT NULL)");
                using (var insert = connection.CreateCommand())
                {
                    insert.CommandText = $"INSERT INTO {PackageTable} (sha256) VALUES ($sha256)";
                    insert.Parameters.AddWithValue("$sha256", package.PackageJsonSha256);
                    insert.ExecuteNonQuery();
                }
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

    /// <summary>Runs a create block and fills its table; an SQLite error there is the package's <c>search.sql</c> at fault.</summary>
    private static void FromSearchSql(string block, Action create)
    {
        try
        {
            create();
        }
        catch (SqliteException ex) when (IsStatementError(ex))
        {
            throw new KnowledgePackageException($"{KnowledgePackage.SkillFolder}/search.sql: {block} does not make the table SPEC/03 §8.3 describes ({ex.Message}).", ex);
        }
    }

    /// <summary>
    /// Whether an SQLite error is the statement's (SQLITE_ERROR: bad SQL, a missing column), so the package's
    /// <c>search.sql</c> is at fault; a busy, locked, unopenable or full database, or an I/O error, is not (SPEC/03 §13.4).
    /// </summary>
    /// <param name="ex">The error.</param>
    /// <returns>True for the statement's fault.</returns>
    internal static bool IsStatementError(SqliteException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex.SqliteErrorCode == 1;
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

    /// <summary>Entries in manifest order: id, title and answers as written, keywords and api joined with one space, the body as SPEC/03 §8.3 cuts it.</summary>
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

    /// <summary>Gotchas in number order: the number as an integer, the title from gotchas.json, the body cut as an entry's.</summary>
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
            body.Value = gotcha.Body;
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
