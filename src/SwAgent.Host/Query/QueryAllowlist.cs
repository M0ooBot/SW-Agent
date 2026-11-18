using System.Collections.Frozen;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace SwAgent.Host.Query;

/// <summary>
/// The members a query may reach (SPEC/01 §8.2, DESIGN.md §11.1), read from <c>allowlist.txt</c>
/// (embedded in the worker). One documentation-comment id per line: <c>T:</c> allows every member
/// <b>declared by</b> that type and by its nested types; <c>M:</c>, <c>P:</c>, <c>F:</c> and
/// <c>E:</c> allow one member. A line starting with <c>-</c> denies instead, and a denial wins
/// over any allowance (<c>-M:System.String.Intern(System.String)</c> inside <c>T:System.String</c>).
/// A member is judged by its original definition's containing type, so <c>"x".GetType()</c> is
/// <c>System.Object.GetType()</c> and is refused although <c>System.String</c> is allowed.
/// </summary>
internal sealed class QueryAllowlist
{
    private const string ResourceName = "SwAgent.Host.Query.allowlist.txt";

    /// <summary>Names members in rejections: fully qualified, with parameter types.</summary>
    private static readonly SymbolDisplayFormat NameFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut);

    private readonly FrozenSet<string> _types;
    private readonly FrozenSet<string> _members;
    private readonly FrozenSet<string> _deniedTypes;
    private readonly FrozenSet<string> _deniedMembers;

    private QueryAllowlist(ImmutableArray<string> entries)
    {
        Entries = entries;
        var allowed = entries.Where(e => e[0] != '-').ToList();
        var denied = entries.Where(e => e[0] == '-').Select(e => e[1..]).ToList();
        _types = allowed.Where(IsType).ToFrozenSet(StringComparer.Ordinal);
        _members = allowed.Where(e => !IsType(e)).ToFrozenSet(StringComparer.Ordinal);
        _deniedTypes = denied.Where(IsType).ToFrozenSet(StringComparer.Ordinal);
        _deniedMembers = denied.Where(e => !IsType(e)).ToFrozenSet(StringComparer.Ordinal);

        static bool IsType(string id) => id.StartsWith("T:", StringComparison.Ordinal);
    }

    /// <summary>The worker's allowlist, from the embedded <c>allowlist.txt</c>.</summary>
    internal static QueryAllowlist Default { get; } = Load();

    /// <summary>Every id in the list, in file order; denials keep their leading <c>-</c>.</summary>
    internal ImmutableArray<string> Entries { get; }

    /// <summary>
    /// Reads an allowlist: one id per line, <c>-</c> before a denied one; blank lines and lines
    /// starting with <c>#</c> are ignored.
    /// </summary>
    /// <param name="text">The file's text.</param>
    /// <returns>The allowlist.</returns>
    /// <exception cref="FormatException">A line is not a documentation-comment id of a type or member.</exception>
    internal static QueryAllowlist Parse(string text)
    {
        var entries = ImmutableArray.CreateBuilder<string>();
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var id = line.StartsWith('-') ? line[1..] : line;
            if (id.Length < 3 || id[1] != ':' || "TMPFE".IndexOf(id[0], StringComparison.Ordinal) < 0 || id.Contains(' ', StringComparison.Ordinal))
                throw new FormatException($"allowlist line {number}: '{line}' is not a T:, M:, P:, F: or E: documentation-comment id (with '-' before a denied one).");
            entries.Add(line);
        }
        return new QueryAllowlist(entries.ToImmutable());
    }

    /// <summary>
    /// Whether a query may reach <paramref name="symbol"/>: it is the query's own (a lambda or a
    /// local function declared in it), or it is not denied and is a delegate's <c>Invoke</c>, a
    /// member of an anonymous type, a listed member, or declared by a listed type or a type
    /// nested in one.
    /// </summary>
    /// <param name="symbol">A method, property, field or event the query reaches.</param>
    /// <param name="queryAssembly">The query compilation's own assembly.</param>
    /// <returns>Whether it is allowed.</returns>
    internal bool IsAllowed(ISymbol symbol, IAssemblySymbol queryAssembly)
    {
        var definition = Definition(symbol);
        if (SymbolEqualityComparer.Default.Equals(definition.ContainingAssembly, queryAssembly))
            return true;
        if (IsDenied(definition))
            return false;
        // Invoking a delegate runs code the query already got past this check (its own lambdas,
        // or method groups, which are checked where they are converted).
        if (definition is IMethodSymbol { MethodKind: MethodKind.DelegateInvoke })
            return true;
        if (DeclarationId(definition) is { } id && _members.Contains(id))
            return true;
        for (var type = definition.ContainingType; type is not null; type = type.ContainingType)
        {
            var original = type.OriginalDefinition;
            if (original.IsAnonymousType)
                return true;
            if (original.IsTupleType && original.TupleUnderlyingType is { } underlying)
                original = underlying.OriginalDefinition;
            if (DeclarationId(original) is { } typeId && _types.Contains(typeId))
                return true;
        }
        return false;
    }

    /// <summary>Whether a denial line covers the member or a type that contains it.</summary>
    private bool IsDenied(ISymbol definition)
    {
        if (DeclarationId(definition) is { } id && _deniedMembers.Contains(id))
            return true;
        for (var type = definition.ContainingType; type is not null; type = type.ContainingType)
        {
            if (DeclarationId(type.OriginalDefinition) is { } typeId && _deniedTypes.Contains(typeId))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The documentation-comment id of a definition, in the form the allowlist is written in.
    /// Roslyn appends <c>~ReturnType</c> to every method's id; the documentation-comment format
    /// needs it only for conversion operators (whose overloads differ by return type alone), so
    /// it is dropped for every other member.
    /// </summary>
    /// <param name="definition">A type or member definition.</param>
    /// <returns>Its id, or null if it has none.</returns>
    internal static string? DeclarationId(ISymbol definition)
    {
        var id = DocumentationCommentId.CreateDeclarationId(definition);
        if (id is null || definition is IMethodSymbol { MethodKind: MethodKind.Conversion })
            return id;
        var returnType = id.IndexOf('~', StringComparison.Ordinal);
        return returnType < 0 ? id : id[..returnType];
    }

    /// <summary>
    /// The definition a member is judged by: the generic definition of a constructed member, and
    /// the static form of an extension method called as an instance method.
    /// </summary>
    /// <param name="symbol">The member as bound.</param>
    /// <returns>Its original definition.</returns>
    internal static ISymbol Definition(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { ReducedFrom: { } unreduced } => unreduced.OriginalDefinition,
        _ => symbol.OriginalDefinition,
    };

    /// <summary>How a rejected member is named: <c>System.Object.GetType()</c>, <c>new System.IO.FileInfo(System.String)</c>.</summary>
    /// <param name="symbol">The member.</param>
    /// <returns>Its name.</returns>
    internal static string DisplayName(ISymbol symbol)
    {
        var definition = Definition(symbol);
        if (definition is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } constructor)
        {
            var parameters = string.Join(", ", constructor.Parameters.Select(p => p.Type.ToDisplayString(NameFormat)));
            return $"new {constructor.ContainingType.ToDisplayString(NameFormat)}({parameters})";
        }
        return definition.ToDisplayString(NameFormat);
    }

    private static QueryAllowlist Load()
    {
        using var stream = typeof(QueryAllowlist).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The worker has no embedded {ResourceName}.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }
}
