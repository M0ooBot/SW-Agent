using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using SwAgent.Core.Errors;

namespace SwAgent.Host.Query;

/// <summary>
/// Why a query did not compile or did not run, as the tool result's <c>error {code, message}</c>
/// (DESIGN.md §10.5): <see cref="ErrorCode.CompileError"/>, <see cref="ErrorCode.RejectedSymbol"/>,
/// <see cref="ErrorCode.QueryFailed"/>, <see cref="ErrorCode.InvalidArgument"/> or
/// <see cref="ErrorCode.Cancelled"/>.
/// </summary>
/// <param name="Code">The error code.</param>
/// <param name="Message">The message for the agent; it lists the problems with their lines.</param>
/// <param name="Problems">The problems one by one (empty for a run-time failure).</param>
internal sealed record QueryError(ErrorCode Code, string Message, ImmutableArray<QueryProblem> Problems)
{
    /// <summary>At most this many problems are listed in <see cref="Message"/>; the rest are counted.</summary>
    internal const int MaxListed = 20;

    /// <summary>The query did not parse as statements or as one expression.</summary>
    /// <param name="problems">The parse errors.</param>
    /// <param name="contract">The source contract and its diagnostic wording.</param>
    /// <returns>A <see cref="ErrorCode.CompileError"/>.</returns>
    internal static QueryError Shape(IEnumerable<QueryProblem> problems, CompileContract contract = CompileContract.Query) => Create(
        ErrorCode.CompileError,
        contract == CompileContract.Script ? "The script must be a synchronous C# method body:" : "The query must be C# statements ending in `return …;`, or one expression, and it did not parse as that:",
        problems,
        hint: null);

    /// <summary>The query compiled with errors.</summary>
    /// <param name="diagnostics">The compilation's diagnostics; only errors are kept.</param>
    /// <param name="contract">The source contract and its diagnostic wording.</param>
    /// <returns>A <see cref="ErrorCode.CompileError"/>.</returns>
    internal static QueryError Compile(IEnumerable<Diagnostic> diagnostics, CompileContract contract = CompileContract.Query)
    {
        var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        var problems = errors.Select(d =>
        {
            var (line, column) = QuerySource.Locate(d.Location, contract);
            return new QueryProblem(d.Id, d.Id + ": " + d.GetMessage(CultureInfo.InvariantCulture), line, column);
        });
        // CS0161 is "not all code paths return a value", reported on the wrapper's Run().
        var hint = contract == CompileContract.Query && errors.Any(d => d.Id == "CS0161")
            ? "A query of several statements ends with `return …;`; a single expression needs neither `return` nor `;`."
            : null;
        return Create(ErrorCode.CompileError, Header(contract), problems, hint);
    }

    /// <summary>The query could not be compiled, for a reason that is not a diagnostic.</summary>
    /// <param name="reason">Why.</param>
    /// <param name="contract">The source contract and its diagnostic wording.</param>
    /// <returns>A <see cref="ErrorCode.CompileError"/>.</returns>
    internal static QueryError Compile(string reason, CompileContract contract = CompileContract.Query) =>
        Create(ErrorCode.CompileError, Header(contract), [new QueryProblem("compile", reason, null, null)], hint: null);

    /// <summary>The query uses constructs or members a read-only query may not use.</summary>
    /// <param name="problems">Each rejected construct or member, named.</param>
    /// <returns>A <see cref="ErrorCode.RejectedSymbol"/>.</returns>
    internal static QueryError Rejected(IEnumerable<QueryProblem> problems) => Create(
        ErrorCode.RejectedSymbol,
        "The query uses what a read-only query may not:",
        problems,
        "A query may use Kit.Read, LINQ, the common collections, strings, Math and Regex (kit_help lists Kit.Read). " +
        "For a verified read that needs the full API, use sw_run_snippet with explicit targets.");

    /// <summary>The script breaks a script contract rule that has a fix to suggest.</summary>
    /// <param name="problems">Each place it does.</param>
    /// <param name="hint">What to do instead.</param>
    /// <returns>A <see cref="ErrorCode.CompileError"/>.</returns>
    internal static QueryError Script(IEnumerable<QueryProblem> problems, string hint) =>
        Create(ErrorCode.CompileError, Header(CompileContract.Script), problems, hint);

    private static string Header(CompileContract contract) => contract == CompileContract.Script
        ? "The script did not compile:"
        : "The query did not compile:";

    private static QueryError Create(ErrorCode code, string header, IEnumerable<QueryProblem> problems, string? hint)
    {
        var list = problems.ToImmutableArray();
        var message = new StringBuilder(header);
        foreach (var problem in list.Take(MaxListed))
            message.Append("\n  ").Append(problem);
        if (list.Length > MaxListed)
            message.Append(CultureInfo.InvariantCulture, $"\n  … and {list.Length - MaxListed} more");
        if (hint is not null)
            message.Append('\n').Append(hint);
        return new QueryError(code, message.ToString(), list);
    }
}
