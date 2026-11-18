using System.Text;

namespace SwAgent.Bridge.Knowledge;

/// <summary>One row of an <c>API-LEDGER.md</c> table.</summary>
/// <param name="Section">The <c>##</c> heading the table sits under (not always an interface name).</param>
/// <param name="Member">The Member cell as written: the call form, with any qualifiers.</param>
/// <param name="Status">The Status cell.</param>
/// <param name="Purpose">The Purpose cell.</param>
/// <param name="On">The On cell, in tables that have that column; otherwise null.</param>
/// <param name="Members">The member part of every backticked identifier in the Member cell.</param>
internal sealed record LedgerRow(string Section, string Member, string Status, string Purpose, string? On, IReadOnlyList<string> Members);

/// <summary>
/// The API ledger of a schema-1 package, parsed from <c>API-LEDGER.md</c> as SPEC/01 §9 says:
/// newlines normalised first; <c>##</c> headings are section names; table rows split on <c>|</c> not
/// preceded by <c>\</c>, with <c>\|</c> unescaped; the header row names the columns (<c>Member</c>,
/// <c>Status</c>, <c>Purpose</c>, and <c>On</c> where present); every backticked identifier in the
/// Member cell is indexed. Tables without Member and Status columns, and tables before the first
/// section, are not ledger tables and are skipped.
/// </summary>
internal sealed class ApiLedger
{
    private readonly Dictionary<string, List<LedgerRow>> _byMember;

    private ApiLedger(IReadOnlyList<LedgerRow> rows)
    {
        Rows = rows;
        _byMember = new Dictionary<string, List<LedgerRow>>(ApiIdentifiers.MemberComparer);
        foreach (var row in rows)
        {
            foreach (var member in row.Members.Distinct(ApiIdentifiers.MemberComparer))
            {
                if (!_byMember.TryGetValue(member, out var list))
                    _byMember[member] = list = [];
                list.Add(row);
            }
        }
    }

    /// <summary>Every ledger row, in file order.</summary>
    public IReadOnlyList<LedgerRow> Rows { get; }

    /// <summary>
    /// The rows that index <paramref name="member"/>: a whole identifier, compared case-insensitively
    /// with the member part of each backticked identifier in the Member cell. Pass the member part
    /// only (<see cref="ApiIdentifiers.TryParseMemberQuery"/> strips an <c>Interface.</c> prefix).
    /// </summary>
    /// <param name="member">A member name.</param>
    /// <returns>The rows, in file order; empty when none.</returns>
    public IReadOnlyList<LedgerRow> Find(string member) =>
        _byMember.TryGetValue(member, out var rows) ? rows : [];

    /// <summary>Parses <c>API-LEDGER.md</c>.</summary>
    /// <param name="markdown">The file's text (CRLF or LF).</param>
    /// <returns>The ledger.</returns>
    public static ApiLedger Parse(string markdown)
    {
        var lines = Markdown.Lines(markdown);
        var outside = Markdown.OutsideFences(lines);
        var rows = new List<LedgerRow>();
        string? section = null;
        TableColumns? table = null;
        var expectSeparator = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!outside[i])
            {
                table = null;
                continue;
            }
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                section = line[3..].Trim();
                table = null;
                continue;
            }
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                section = null;
                table = null;
                continue;
            }
            if (!line.TrimStart().StartsWith('|'))
            {
                table = null;
                continue;
            }

            var cells = SplitRow(line);
            if (table is null)
            {
                // The first row of a table is its header; a ledger table names Member and Status.
                table = TableColumns.FromHeader(cells);
                expectSeparator = true;
                continue;
            }
            if (expectSeparator)
            {
                expectSeparator = false;
                if (IsSeparatorRow(cells))
                    continue;
                // No delimiter row: not a table after all.
                table = TableColumns.NotLedger;
            }
            if (section is null || !table.IsLedger)
                continue;

            var member = TableColumns.Cell(cells, table.Member);
            var members = ApiIdentifiers.BacktickedIdentifiers(member).Select(ApiIdentifiers.MemberPart).ToList();
            rows.Add(new LedgerRow(
                section,
                member,
                TableColumns.Cell(cells, table.Status),
                TableColumns.Cell(cells, table.Purpose),
                table.On >= 0 ? TableColumns.Cell(cells, table.On) : null,
                members));
        }
        return new ApiLedger(rows);
    }

    /// <summary>
    /// The cells of a table row: split on <c>|</c> not preceded by <c>\</c>, the outer pipes dropped,
    /// <c>\|</c> unescaped, each cell trimmed.
    /// </summary>
    /// <param name="line">A table row.</param>
    /// <returns>Its cells.</returns>
    internal static IReadOnlyList<string> SplitRow(string line)
    {
        var text = line.Trim();
        var cells = new List<string>();
        var cell = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] == '|')
            {
                cell.Append('|');
                i++;
            }
            else if (c == '|')
            {
                cells.Add(cell.ToString().Trim());
                cell.Clear();
            }
            else
            {
                cell.Append(c);
            }
        }
        cells.Add(cell.ToString().Trim());

        // A leading pipe leaves an empty first cell, a trailing (unescaped) pipe an empty last one.
        if (text.StartsWith('|'))
            cells.RemoveAt(0);
        if (text.Length > 1 && text.EndsWith('|') && text[^2] != '\\' && cells.Count > 0)
            cells.RemoveAt(cells.Count - 1);
        return cells;
    }

    private static bool IsSeparatorRow(IReadOnlyList<string> cells) =>
        cells.Count > 0 && cells.All(c => c.Length > 0 && c.Trim(':').Length > 0 && c.Trim(':').All(ch => ch == '-'));

    /// <summary>Where a table's columns are, from its header row (-1: absent).</summary>
    private sealed record TableColumns(int Member, int Status, int Purpose, int On)
    {
        public static TableColumns NotLedger { get; } = new(-1, -1, -1, -1);

        public bool IsLedger => Member >= 0 && Status >= 0;

        public static TableColumns FromHeader(IReadOnlyList<string> header)
        {
            int Index(string name)
            {
                for (var i = 0; i < header.Count; i++)
                {
                    if (string.Equals(header[i], name, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
                return -1;
            }
            return new TableColumns(Index("Member"), Index("Status"), Index("Purpose"), Index("On"));
        }

        public static string Cell(IReadOnlyList<string> cells, int index) =>
            index >= 0 && index < cells.Count ? cells[index] : "";
    }
}
