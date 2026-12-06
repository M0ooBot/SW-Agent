using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SwAgent.Host.Query;

/// <summary>
/// Refuses scripts that test or cast against a COM event interface (the interop's <c>_Event</c> interfaces, such as
/// <c>DPartDocEvents_Event</c>): <c>is</c>, <c>as</c>, a cast, a type pattern or <c>typeof</c>. .NET answers a type test
/// or cast of a SolidWorks object to one with <c>IConnectionPointContainer.FindConnectionPoint</c> for that event
/// interface, and when the document does not raise those events (part events on an assembly or a drawing) SolidWorks
/// faults and hangs for seconds, the first time in a session (#51). A contract check, like
/// <see cref="ScriptSynchronous"/>: it sees what the script names, not what reflection does.
/// </summary>
internal static class ScriptEventInterfaces
{
    /// <summary>What the agent is told to do instead.</summary>
    internal const string Hint =
        "Classify a document with IPartDoc, IAssemblyDoc or IDrawingDoc, and subscribe to its events through its own type " +
        "(PartDoc, AssemblyDoc, DrawingDoc), never through a *Events_Event interface (#51).";

    internal static List<QueryProblem> Find(IOperation body, CancellationToken cancel)
    {
        var problems = new List<QueryProblem>();
        var pending = new Stack<IOperation>();
        pending.Push(body);
        while (pending.TryPop(out var operation))
        {
            cancel.ThrowIfCancellationRequested();
            var (named, how) = operation switch
            {
                IIsTypeOperation test => (test.TypeOperand, "is"),
                IConversionOperation { IsImplicit: false, IsTryCast: true } conversion => (conversion.Type, "as"),
                IConversionOperation { IsImplicit: false } conversion => (conversion.Type, "a cast to"),
                ITypeOfOperation type => (type.TypeOperand, "typeof"),
                IDeclarationPatternOperation pattern => (pattern.MatchedType, "a type pattern for"),
                ITypePatternOperation pattern => (pattern.MatchedType, "a type pattern for"),
                IRecursivePatternOperation pattern => (pattern.MatchedType, "a type pattern for"),
                _ => (null, null),
            };
            if (named is not null && IsEventInterface(named))
            {
                var (line, column) = QuerySource.Locate(operation.Syntax.GetLocation(), CompileContract.Script);
                problems.Add(new QueryProblem(named.Name,
                    $"{how} {named.Name}: a type test or cast against a COM event interface makes .NET call FindConnectionPoint for it, " +
                    "which crashes SolidWorks when the document does not raise those events (#51).",
                    line, column));
            }
            foreach (var child in operation.ChildOperations.Reverse())
                pending.Push(child);
        }
        problems.Sort((a, b) => (a.Line ?? 0, a.Column ?? 0).CompareTo((b.Line ?? 0, b.Column ?? 0)));
        return problems;
    }

    /// <summary>An interface marked [ComEventInterface], as every interop <c>_Event</c> interface is.</summary>
    internal static bool IsEventInterface(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Interface } named
        && named.GetAttributes().Any(attribute => attribute.AttributeClass is { Name: "ComEventInterfaceAttribute" } attributeClass
            && attributeClass.ContainingNamespace.ToDisplayString() == "System.Runtime.InteropServices");
}
