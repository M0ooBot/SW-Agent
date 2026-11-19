using System.Text.RegularExpressions;

namespace SwAgent.Bridge.Knowledge;

/// <summary>An API name: <c>Member</c>, or <c>Interface.Member</c> when an interface is named.</summary>
/// <param name="Interface">The interface, or null.</param>
/// <param name="Member">The member.</param>
internal readonly record struct ApiName(string? Interface, string Member)
{
    /// <summary>
    /// A member tag as the package writes it (a ledger row's <c>members</c>, a gotcha's
    /// <c>members</c>): the part after the last dot is the member, anything before it the interface.
    /// </summary>
    /// <param name="tag">The tag, such as <c>IModelDocExtension.SelectByID2</c> or <c>SelectByID2</c>.</param>
    /// <returns>The name.</returns>
    public static ApiName FromTag(string tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        var dot = tag.LastIndexOf('.');
        return dot < 0 ? new(null, tag) : new(tag[..dot], tag[(dot + 1)..]);
    }

    /// <summary>The name as written: <c>Interface.Member</c> or <c>Member</c>.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => Interface is null ? Member : Interface + "." + Member;
}

/// <summary>The rows (ledger rows, gotchas) that answer an API name query, by <see cref="ApiIdentifiers.Match"/>.</summary>
/// <typeparam name="T">The row type.</typeparam>
/// <param name="Rows">The matching rows, in the order given.</param>
/// <param name="InterfaceUnmatched">
/// True when the query named an interface that no matching row carries, so <paramref name="Rows"/>
/// holds every member-part match (SPEC/03 §12.3); false otherwise.
/// </param>
internal sealed record ApiMatch<T>(IReadOnlyList<T> Rows, bool InterfaceUnmatched);

/// <summary>
/// API member names in lookups (SPEC/03 §12.3): what an agent may pass, and which package rows a
/// query names. COM names compare case-insensitively.
/// </summary>
internal static partial class ApiIdentifiers
{
    /// <summary>How interface and member names compare: COM names are case-insensitive.</summary>
    public static StringComparer NameComparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>A member query: <c>Member</c> or <c>Interface.Member</c>.</summary>
    [GeneratedRegex(@"^(?:(?<interface>[A-Za-z_][A-Za-z0-9_]*)\.)?(?<member>[A-Za-z_][A-Za-z0-9_]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex MemberQuery();

    /// <summary>Parses what an agent passes as a member: <c>Member</c> or <c>Interface.Member</c>, optionally in backticks.</summary>
    /// <param name="text">The argument.</param>
    /// <param name="name">The parsed name.</param>
    /// <returns>Whether the text has that form.</returns>
    public static bool TryParseMemberQuery(string? text, out ApiName name)
    {
        name = default;
        if (text is null)
            return false;
        var trimmed = text.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '`' && trimmed[^1] == '`')
            trimmed = trimmed[1..^1].Trim();
        var match = MemberQuery().Match(trimmed);
        if (!match.Success)
            return false;
        var group = match.Groups["interface"];
        name = new ApiName(group.Success ? group.Value : null, match.Groups["member"].Value);
        return true;
    }

    /// <summary>
    /// The rows a query names (SPEC/03 §12.3). A row matches when one of its members has the
    /// query's member part. When the query names an interface and some matching rows carry it (on
    /// the matching member, or as the row's own interface), only those are returned; when none do,
    /// every member-part match is, with <see cref="ApiMatch{T}.InterfaceUnmatched"/> set (most rows
    /// name no interface, and members are inherited across interfaces).
    /// </summary>
    /// <typeparam name="T">The row type.</typeparam>
    /// <param name="rows">The rows, in the order to keep.</param>
    /// <param name="query">The query.</param>
    /// <param name="members">A row's member names.</param>
    /// <param name="rowInterface">A row's own interface (a ledger row's section interface), or null.</param>
    /// <returns>The matching rows.</returns>
    public static ApiMatch<T> Match<T>(IEnumerable<T> rows, ApiName query, Func<T, IReadOnlyList<ApiName>> members, Func<T, string?> rowInterface)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(rowInterface);
        var comparer = NameComparer;
        var byMember = rows.Where(r => members(r).Any(m => comparer.Equals(m.Member, query.Member))).ToList();
        if (query.Interface is not { } wanted || byMember.Count == 0)
            return new(byMember, false);

        var carrying = byMember
            .Where(r => comparer.Equals(rowInterface(r), wanted)
                || members(r).Any(m => comparer.Equals(m.Member, query.Member) && comparer.Equals(m.Interface, wanted)))
            .ToList();
        return carrying.Count > 0 ? new(carrying, false) : new(byMember, true);
    }

    /// <summary>The note a lookup carries when <see cref="ApiMatch{T}.InterfaceUnmatched"/> is set (SPEC/03 §12.3).</summary>
    /// <param name="query">The query, which names an interface.</param>
    /// <param name="what">What the rows are: <c>row</c> for the ledger, <c>gotcha</c> for gotchas.</param>
    /// <returns>The note.</returns>
    public static string InterfaceUnmatchedNote(ApiName query, string what = "row") =>
        $"no {what} names {query.Interface}; {what}s for {query.Member} on other or unnamed interfaces";
}
