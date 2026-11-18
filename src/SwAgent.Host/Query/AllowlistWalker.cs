using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SwAgent.Host.Query;

/// <summary>
/// The allowlist walk (SPEC/01 §8.2): over the IOperation tree of a query that compiled, not over
/// its syntax, so the members bound implicitly are seen too: LINQ query clauses, foreach's
/// <c>GetEnumerator</c>/<c>MoveNext</c>/<c>Current</c>/<c>Dispose</c>, collection-initializer
/// <c>Add</c>, interpolated-string handlers, user-defined conversions and operators,
/// deconstruction, patterns, indices and ranges. Every method, property, field, event,
/// constructor and operator reached is checked with <see cref="QueryAllowlist.IsAllowed"/>.
/// Lambdas and local functions declared in the query are part of the tree, so they are walked,
/// not exempted.
/// </summary>
internal static class AllowlistWalker
{
    /// <summary>Walks the body of <c>Run()</c> and adds every member and construct it may not reach.</summary>
    /// <param name="body">The body of the wrapper's <c>Run()</c>.</param>
    /// <param name="model">The semantic model of a compilation with no errors.</param>
    /// <param name="allowlist">The allowlist.</param>
    /// <param name="problems">Where each rejection is added.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    internal static void Walk(BlockSyntax body, SemanticModel model, QueryAllowlist allowlist, ProblemList problems, CancellationToken cancellationToken)
    {
        var root = model.GetOperation(body, cancellationToken)
            ?? throw new InvalidOperationException("The query's body has no operation tree.");
        var own = model.Compilation.Assembly;
        var pending = new Stack<IOperation>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = pending.Pop();
            foreach (var (member, location) in MembersReached(operation, model))
            {
                if (member is not null && !allowlist.IsAllowed(member, own))
                    problems.AddMember(member, location);
            }
            CheckConstructs(operation, problems);
            foreach (var child in operation.ChildOperations)
                pending.Push(child);
        }
    }

    /// <summary>The members one operation reaches, explicitly or implicitly.</summary>
    private static IEnumerable<(ISymbol? Member, Location Location)> MembersReached(IOperation operation, SemanticModel model)
    {
        var here = operation.Syntax.GetLocation();
        switch (operation)
        {
            case IInvocationOperation invocation:
                yield return (invocation.TargetMethod, here);
                break;
            case IMethodReferenceOperation reference:
                yield return (reference.Method, here);
                break;
            case IPropertyReferenceOperation property:
                yield return (property.Property, here);
                break;
            case IFieldReferenceOperation field:
                yield return (field.Field, here);
                break;
            case IEventReferenceOperation e:
                yield return (e.Event, here);
                break;
            case IObjectCreationOperation creation:
                yield return (creation.Constructor, here);
                break;
            case IBinaryOperation binary:
                yield return (binary.OperatorMethod, here);
                break;
            case IUnaryOperation unary:
                yield return (unary.OperatorMethod, here);
                break;
            case IIncrementOrDecrementOperation increment:
                yield return (increment.OperatorMethod, here);
                break;
            case ICompoundAssignmentOperation compound:
                yield return (compound.OperatorMethod, here);
                yield return (compound.InConversion.MethodSymbol, here);
                yield return (compound.OutConversion.MethodSymbol, here);
                break;
            case IConversionOperation conversion:
                yield return (conversion.OperatorMethod, here);
                break;
            case ICoalesceOperation coalesce:
                yield return (coalesce.ValueConversion.MethodSymbol, here);
                break;
            case IWithOperation with:
                yield return (with.CloneMethod, here);
                break;
            case ICollectionExpressionOperation collection:
                yield return (collection.ConstructMethod, here);
                break;
            case IRangeOperation range:
                yield return (range.Method, here);
                break;
            case IImplicitIndexerReferenceOperation indexer:
                yield return (indexer.LengthSymbol, here);
                yield return (indexer.IndexerSymbol, here);
                break;
            case IRecursivePatternOperation pattern:
                yield return (pattern.DeconstructSymbol, here);
                break;
            case IListPatternOperation list:
                yield return (list.LengthSymbol, here);
                yield return (list.IndexerSymbol, here);
                break;
            case ISlicePatternOperation slice:
                yield return (slice.SliceSymbol, here);
                break;
            case IForEachLoopOperation { Syntax: CommonForEachStatementSyntax loop }:
                // The enumerator pattern is not in the operation tree; the semantic model has it.
                var info = model.GetForEachStatementInfo(loop);
                var source = loop.Expression.GetLocation();
                yield return (info.GetEnumeratorMethod, source);
                yield return (info.MoveNextMethod, source);
                yield return (info.CurrentProperty, source);
                yield return (info.DisposeMethod, source);
                if (loop is ForEachVariableStatementSyntax deconstructing)
                {
                    foreach (var method in DeconstructMethods(model.GetDeconstructionInfo(deconstructing)))
                        yield return (method, deconstructing.Variable.GetLocation());
                }
                break;
            case IDeconstructionAssignmentOperation { Syntax: AssignmentExpressionSyntax assignment }:
                foreach (var method in DeconstructMethods(model.GetDeconstructionInfo(assignment)))
                    yield return (method, here);
                break;
        }
    }

    /// <summary>The <c>Deconstruct</c> methods of a (possibly nested) deconstruction.</summary>
    private static IEnumerable<IMethodSymbol?> DeconstructMethods(DeconstructionInfo info)
    {
        var pending = new Stack<DeconstructionInfo>();
        pending.Push(info);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            yield return current.Method;
            yield return current.Conversion?.MethodSymbol;
            foreach (var nested in current.Nested)
                pending.Push(nested);
        }
    }

    /// <summary>
    /// Constructs only the bound tree shows: creating an instance of a type parameter (which calls
    /// <c>Activator.CreateInstance</c>), and, as a second line behind <see cref="ForbiddenConstructs"/>,
    /// dynamic operations, function-pointer calls and values of expression-tree types.
    /// </summary>
    private static void CheckConstructs(IOperation operation, ProblemList problems)
    {
        var location = operation.Syntax.GetLocation();
        switch (operation)
        {
            case ITypeParameterObjectCreationOperation:
                problems.AddConstruct("new T()", location, "`new T()` on a type parameter (System.Activator.CreateInstance) is not allowed in a query");
                break;
            case IDynamicInvocationOperation or IDynamicMemberReferenceOperation or IDynamicObjectCreationOperation or IDynamicIndexerAccessOperation:
                problems.AddConstruct("dynamic", location);
                break;
            case IFunctionPointerInvocationOperation:
                problems.AddConstruct("function pointer", location);
                break;
        }
        if (operation.Type is { } type && ForbiddenConstructs.InExpressionsNamespace(type))
            problems.AddConstruct(ForbiddenConstructs.ExpressionsNamespace, location);
    }
}
