using System.Collections.Frozen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SwAgent.Host.Query;

/// <summary>
/// The allowlist walk (SPEC/01 §8.2): over the IOperation tree of a query that compiled, not over
/// its syntax, so the members bound implicitly are seen too: LINQ query clauses, foreach's
/// enumerator pattern and element conversions, collection-initializer <c>Add</c>,
/// interpolated-string handlers, user-defined conversions and operators (tuple <c>==</c> element
/// by element included), deconstruction, patterns, indices and ranges, collection-expression
/// spreads, and <c>using</c>'s <c>Dispose</c>. Every method, property, field, event, constructor
/// and operator reached is checked with <see cref="QueryAllowlist.IsAllowed"/>. Lambdas and local
/// functions declared in the query are part of the tree, so they are walked, not exempted.
/// </summary>
/// <remarks>
/// <b>Fail closed.</b> Only the operation kinds in <see cref="HandledKinds"/> are accepted, each
/// because it reaches no member or because the walk checks every member it reaches; any other
/// kind (a new language feature, a construct the walk does not understand) is rejected by name.
/// </remarks>
internal static class AllowlistWalker
{
    /// <summary>
    /// The operation kinds a query may contain. Kinds that reach members are handled in
    /// <see cref="MembersReached"/>; the rest reach none of their own (their children are walked).
    /// </summary>
    internal static readonly FrozenSet<OperationKind> HandledKinds = new[]
    {
        // Statements and structure.
        OperationKind.Block, OperationKind.VariableDeclarationGroup, OperationKind.VariableDeclaration,
        OperationKind.VariableDeclarator, OperationKind.VariableInitializer, OperationKind.Switch,
        OperationKind.SwitchCase, OperationKind.CaseClause, OperationKind.Loop, OperationKind.Labeled,
        OperationKind.Branch, OperationKind.Empty, OperationKind.Return, OperationKind.YieldBreak,
        OperationKind.YieldReturn, OperationKind.Try, OperationKind.CatchClause, OperationKind.Using,
        OperationKind.UsingDeclaration, OperationKind.ExpressionStatement, OperationKind.LocalFunction,
        OperationKind.Throw,

        // Values and references.
        OperationKind.Literal, OperationKind.Utf8String, OperationKind.DefaultValue, OperationKind.SizeOf,
        OperationKind.NameOf, OperationKind.LocalReference, OperationKind.ParameterReference,
        OperationKind.InstanceReference, OperationKind.Discard, OperationKind.DeclarationExpression,
        OperationKind.ArrayElementReference, OperationKind.FieldReference, OperationKind.PropertyReference,
        OperationKind.EventReference, OperationKind.MethodReference, OperationKind.ImplicitIndexerReference,

        // Calls, creation, conversion, operators.
        OperationKind.Invocation, OperationKind.Argument, OperationKind.ObjectCreation,
        OperationKind.AnonymousObjectCreation, OperationKind.ArrayCreation, OperationKind.ArrayInitializer,
        OperationKind.ObjectOrCollectionInitializer, OperationKind.MemberInitializer,
        OperationKind.CollectionExpression, OperationKind.Spread, OperationKind.Tuple,
        OperationKind.DelegateCreation, OperationKind.AnonymousFunction, OperationKind.Conversion,
        OperationKind.Unary, OperationKind.Binary, OperationKind.TupleBinary, OperationKind.Increment,
        OperationKind.Decrement, OperationKind.SimpleAssignment, OperationKind.CompoundAssignment,
        OperationKind.CoalesceAssignment, OperationKind.DeconstructionAssignment,
        OperationKind.EventAssignment, OperationKind.Conditional, OperationKind.Coalesce,
        OperationKind.ConditionalAccess, OperationKind.ConditionalAccessInstance, OperationKind.Range,
        OperationKind.With, OperationKind.TranslatedQuery, OperationKind.IsType,

        // Strings.
        OperationKind.InterpolatedString, OperationKind.InterpolatedStringText, OperationKind.Interpolation,
        OperationKind.InterpolatedStringHandlerCreation, OperationKind.InterpolatedStringAddition,
        OperationKind.InterpolatedStringAppendLiteral, OperationKind.InterpolatedStringAppendFormatted,
        OperationKind.InterpolatedStringAppendInvalid, OperationKind.InterpolatedStringHandlerArgumentPlaceholder,

        // Patterns.
        OperationKind.IsPattern, OperationKind.ConstantPattern, OperationKind.DeclarationPattern,
        OperationKind.TypePattern, OperationKind.RelationalPattern, OperationKind.NegatedPattern,
        OperationKind.BinaryPattern, OperationKind.DiscardPattern, OperationKind.RecursivePattern,
        OperationKind.PropertySubpattern, OperationKind.ListPattern, OperationKind.SlicePattern,
        OperationKind.SwitchExpression, OperationKind.SwitchExpressionArm,
    }.ToFrozenSet();

    /// <summary>Walks the body of <c>Run()</c> and adds every member and construct it may not reach.</summary>
    /// <param name="body">The body of the wrapper's <c>Run()</c>.</param>
    /// <param name="model">The semantic model of a compilation with no errors.</param>
    /// <param name="allowlist">The allowlist.</param>
    /// <param name="problems">Where each rejection is added.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    internal static void Walk(BlockSyntax body, SemanticModel model, QueryAllowlist allowlist, ProblemList problems, CancellationToken cancellationToken) =>
        Walk(body, model, allowlist, problems, HandledKinds, cancellationToken);

    /// <summary>The walk, with the set of accepted operation kinds given (tests take one out to see it refused).</summary>
    internal static void Walk(
        BlockSyntax body,
        SemanticModel model,
        QueryAllowlist allowlist,
        ProblemList problems,
        IReadOnlySet<OperationKind> handledKinds,
        CancellationToken cancellationToken)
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
            Check(operation, model, allowlist, own, problems, handledKinds);
            // nameof evaluates nothing (it is a constant string; ForbiddenConstructs limits it to
            // the query's own locals), and its argument may be a method group, which has no kind.
            if (operation.Kind == OperationKind.NameOf)
                continue;
            foreach (var child in operation.ChildOperations)
                pending.Push(child);
        }
    }

    /// <summary>Checks one operation (not its children) with the worker's set of accepted kinds.</summary>
    /// <param name="operation">The operation.</param>
    /// <param name="model">The semantic model it comes from.</param>
    /// <param name="allowlist">The allowlist.</param>
    /// <param name="problems">Where each rejection is added.</param>
    internal static void Check(IOperation operation, SemanticModel model, QueryAllowlist allowlist, ProblemList problems) =>
        Check(operation, model, allowlist, model.Compilation.Assembly, problems, HandledKinds);

    private static void Check(
        IOperation operation,
        SemanticModel model,
        QueryAllowlist allowlist,
        IAssemblySymbol own,
        ProblemList problems,
        IReadOnlySet<OperationKind> handledKinds)
    {
        if (!handledKinds.Contains(operation.Kind))
        {
            Refuse(operation, problems);
            return;
        }
        foreach (var (member, location) in MembersReached(operation, model, problems))
        {
            if (member is not null && !IsCompilersInterpolation(operation, member) && !allowlist.IsAllowed(member, own))
                problems.AddMember(member, location);
        }
        CheckTypes(operation, problems);
    }

    /// <summary>
    /// Whether <paramref name="member"/> is the compiler's own use of the interpolated-string
    /// handler for a <c>$"…"</c> string: the handler's creation and its <c>Append…</c> calls, which
    /// the compiler generates (implicit operations directly under the handler creation or an
    /// append). The query cannot name the handler (<see cref="ForbiddenConstructs"/>), so it can
    /// neither copy it nor call it any other way.
    /// </summary>
    private static bool IsCompilersInterpolation(IOperation operation, ISymbol member) =>
        operation.IsImplicit
        && ForbiddenConstructs.IsCompilerOnly(member.ContainingType)
        && operation.Parent?.Kind is OperationKind.InterpolatedStringHandlerCreation
            or OperationKind.InterpolatedStringAppendLiteral
            or OperationKind.InterpolatedStringAppendFormatted
            or OperationKind.InterpolatedStringAppendInvalid;

    /// <summary>The members one operation reaches, explicitly or implicitly.</summary>
    private static IEnumerable<(ISymbol? Member, Location Location)> MembersReached(IOperation operation, SemanticModel model, ProblemList problems)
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
            case IArgumentOperation argument:
                yield return (argument.InConversion.MethodSymbol, here);
                yield return (argument.OutConversion.MethodSymbol, here);
                break;
            case IBinaryOperation binary:
                yield return (binary.OperatorMethod, here);
                if (binary is { OperatorMethod: { } userDefined, OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr })
                {
                    // A user-defined && or || also calls the type's operator true or false, which
                    // the operation does not expose: check every candidate.
                    foreach (var candidate in Operators(userDefined.ContainingType, "op_True", "op_False"))
                        yield return (candidate, here);
                }
                break;
            case ITupleBinaryOperation tuple:
                // The element-wise == / != are not in the tree: check every user-defined candidate.
                foreach (var candidate in TupleElementOperators(tuple))
                    yield return (candidate, here);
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
                if (conversion.GetConversion().IsInterpolatedString)
                {
                    // To FormattableString or IFormattable: built by FormattableStringFactory, out of
                    // the walk's sight. A query has no use for it; only string is accepted.
                    problems.AddConstruct(
                        "interpolated string as " + conversion.Type?.ToDisplayString(),
                        here,
                        $"an interpolated string converted to {conversion.Type?.ToDisplayString()} is not allowed in a query; only string is");
                }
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
            case ISpreadOperation spread:
                yield return (spread.ElementConversion.MethodSymbol, here);
                foreach (var member in EnumerationMembers(spread.Operand.Type, problems, spread.Operand.Syntax.GetLocation()))
                    yield return (member, here);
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
            case IForEachLoopOperation forEach:
                // The enumerator pattern and the element conversions are not in the tree; the
                // semantic model has them, found through the syntax. Any other shape is refused.
                if (forEach.Syntax is not CommonForEachStatementSyntax loop)
                {
                    RefuseShape(forEach, problems);
                    break;
                }
                var info = model.GetForEachStatementInfo(loop);
                var source = loop.Expression.GetLocation();
                yield return (info.GetEnumeratorMethod, source);
                yield return (info.MoveNextMethod, source);
                yield return (info.CurrentProperty, source);
                yield return (info.DisposeMethod, source);
                yield return (info.ElementConversion.MethodSymbol, source);
                yield return (info.CurrentConversion.MethodSymbol, source);
                if (loop is ForEachVariableStatementSyntax deconstructing)
                {
                    foreach (var method in DeconstructMethods(model.GetDeconstructionInfo(deconstructing)))
                        yield return (method, deconstructing.Variable.GetLocation());
                }
                break;
            case IDeconstructionAssignmentOperation deconstruction:
                if (deconstruction.Syntax is not AssignmentExpressionSyntax assignment)
                {
                    RefuseShape(deconstruction, problems);
                    break;
                }
                foreach (var method in DeconstructMethods(model.GetDeconstructionInfo(assignment)))
                    yield return (method, here);
                break;
            case IUsingOperation usingStatement:
                foreach (var method in DisposeMethods(usingStatement.Resources))
                    yield return (method, here);
                break;
            case IUsingDeclarationOperation usingDeclaration:
                foreach (var method in DisposeMethods(usingDeclaration.DeclarationGroup))
                    yield return (method, here);
                break;
        }
    }

    /// <summary>An operation whose implicit members are found through its syntax, in a shape the walk does not know.</summary>
    private static void RefuseShape(IOperation operation, ProblemList problems)
    {
        var name = "operation " + operation.Kind;
        problems.AddConstruct(name, operation.Syntax.GetLocation(), $"the query uses a construct the read-only check does not accept ({name} as {operation.Syntax.Kind()})");
    }

    /// <summary>Every operator method of the given names declared by a type or its base types.</summary>
    private static IEnumerable<IMethodSymbol> Operators(INamedTypeSymbol? type, params string[] names)
    {
        for (var t = type; t is not null; t = t.BaseType)
        {
            foreach (var name in names)
            {
                foreach (var method in t.GetMembers(name).OfType<IMethodSymbol>())
                    yield return method;
            }
        }
    }

    /// <summary>
    /// Kinds outside <see cref="HandledKinds"/>: the known dangerous ones by their construct name,
    /// anything else by its operation kind.
    /// </summary>
    private static void Refuse(IOperation operation, ProblemList problems)
    {
        var location = operation.Syntax.GetLocation();
        switch (operation.Kind)
        {
            case OperationKind.TypeParameterObjectCreation:
                problems.AddConstruct("new T()", location, "`new T()` on a type parameter (System.Activator.CreateInstance) is not allowed in a query");
                break;
            case OperationKind.DynamicInvocation or OperationKind.DynamicMemberReference
                or OperationKind.DynamicObjectCreation or OperationKind.DynamicIndexerAccess:
                problems.AddConstruct("dynamic", location);
                break;
            case OperationKind.FunctionPointerInvocation:
                problems.AddConstruct("function pointer", location);
                break;
            case OperationKind.Lock:
                problems.AddConstruct("lock", location);
                break;
            case OperationKind.Await:
                problems.AddConstruct("await", location);
                break;
            case OperationKind.TypeOf:
                problems.AddConstruct("typeof", location);
                break;
            default:
                var name = "operation " + operation.Kind;
                problems.AddConstruct(name, location, $"the query uses a construct the read-only check does not accept ({name})");
                break;
        }
    }

    /// <summary>
    /// Values whose type a query may not handle explicitly: expression trees (a second line behind
    /// <see cref="ForbiddenConstructs"/>), and the compiler-only interpolation handler outside the
    /// compiler's own (implicit) use of it.
    /// </summary>
    private static void CheckTypes(IOperation operation, ProblemList problems)
    {
        if (operation.Type is not { } type)
            return;
        if (ForbiddenConstructs.InExpressionsNamespace(type))
            problems.AddConstruct(ForbiddenConstructs.ExpressionsNamespace, operation.Syntax.GetLocation());
        if (!operation.IsImplicit && ForbiddenConstructs.IsCompilerOnly(type))
            problems.AddConstruct(ForbiddenConstructs.CompilerOnlyType, operation.Syntax.GetLocation());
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
    /// The user-defined <c>==</c> (or <c>!=</c>) operators a tuple comparison may call, element
    /// pair by element pair (nested tuples included). Every candidate declared by either element
    /// type (or a base type, or the type under a <c>Nullable</c>) is returned, so overload
    /// resolution cannot pick one the check did not see. Built-in comparisons have none.
    /// </summary>
    private static IEnumerable<IMethodSymbol> TupleElementOperators(ITupleBinaryOperation tuple)
    {
        var name = tuple.OperatorKind == BinaryOperatorKind.NotEquals ? "op_Inequality" : "op_Equality";
        var pending = new Stack<(IOperation? Left, ITypeSymbol? LeftType, IOperation? Right, ITypeSymbol? RightType)>();
        pending.Push((tuple.LeftOperand, tuple.LeftOperand.Type, tuple.RightOperand, tuple.RightOperand.Type));
        while (pending.Count > 0)
        {
            var (left, leftType, right, rightType) = pending.Pop();
            var leftElements = TupleElements(left, leftType);
            var rightElements = TupleElements(right, rightType);
            if (leftElements is not null && rightElements is not null && leftElements.Count == rightElements.Count)
            {
                for (var i = 0; i < leftElements.Count; i++)
                    pending.Push((leftElements[i].Operation, leftElements[i].Type, rightElements[i].Operation, rightElements[i].Type));
                continue;
            }
            foreach (var type in new[] { leftType, rightType })
            {
                for (var t = Unwrap(type); t is not null; t = t.BaseType)
                {
                    foreach (var method in t.GetMembers(name).OfType<IMethodSymbol>())
                        yield return method;
                }
            }
        }

        static ITypeSymbol? Unwrap(ITypeSymbol? type) =>
            type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                ? nullable.TypeArguments[0]
                : type;
    }

    /// <summary>The elements of a tuple operand: from a tuple literal, else from its tuple type; null when it is no tuple.</summary>
    private static List<(IOperation? Operation, ITypeSymbol? Type)>? TupleElements(IOperation? operand, ITypeSymbol? type)
    {
        while (operand is IConversionOperation { IsImplicit: true } conversion)
            operand = conversion.Operand;
        if (operand is ITupleOperation literal)
            return [.. literal.Elements.Select(e => ((IOperation?)e, e.Type))];
        if (type is INamedTypeSymbol { IsTupleType: true } tupleType)
            return [.. tupleType.TupleElements.Select(f => ((IOperation?)null, (ITypeSymbol?)f.Type))];
        return null;
    }

    /// <summary>
    /// The enumeration members a spread (<c>[.. x]</c>) calls: <c>GetEnumerator</c>, and its
    /// enumerator's <c>MoveNext</c> and <c>Current</c>, found as the compiler finds them (instance
    /// members first, then <c>IEnumerable&lt;T&gt;</c> or <c>IEnumerable</c>). A type with none is refused.
    /// </summary>
    private static IEnumerable<ISymbol?> EnumerationMembers(ITypeSymbol? type, ProblemList problems, Location location)
    {
        var getEnumerator = type is null ? null : FindParameterless<IMethodSymbol>(type, "GetEnumerator")
            ?? EnumerableInterfaceGetEnumerator(type);
        if (getEnumerator is null)
        {
            problems.AddConstruct("spread", location, $"a spread over {type?.ToDisplayString() ?? "this value"} is not allowed in a query");
            yield break;
        }
        yield return getEnumerator;
        var enumerator = getEnumerator.ReturnType;
        yield return FindParameterless<IMethodSymbol>(enumerator, "MoveNext");
        yield return FindParameterless<IPropertySymbol>(enumerator, "Current");
    }

    private static IMethodSymbol? EnumerableInterfaceGetEnumerator(ITypeSymbol type)
    {
        var interfaces = type.AllInterfaces.ToList();
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Interface } self)
            interfaces.Insert(0, self);
        var generic = interfaces.FirstOrDefault(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            ?? interfaces.FirstOrDefault(i => i.SpecialType == SpecialType.System_Collections_IEnumerable);
        return generic?.GetMembers("GetEnumerator").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.IsEmpty);
    }

    /// <summary>
    /// The <c>Dispose</c> a <c>using</c> calls for each resource: a ref struct's own <c>Dispose()</c>
    /// (pattern-based); otherwise the type's implementation of <see cref="IDisposable.Dispose"/>
    /// when the type is known, else <see cref="IDisposable.Dispose"/> itself. A resource with none
    /// yields null and fails to compile anyway.
    /// </summary>
    private static IEnumerable<IMethodSymbol?> DisposeMethods(IOperation? resources)
    {
        if (resources is null)
            yield break;
        IEnumerable<ITypeSymbol?> types = resources is IVariableDeclarationGroupOperation group
            ? group.Declarations.SelectMany(d => d.Declarators).Select(d => (ITypeSymbol?)d.Symbol.Type)
            : [resources.Type];
        foreach (var type in types)
        {
            if (type is null)
                continue;
            if (type.IsRefLikeType)
            {
                yield return FindParameterless<IMethodSymbol>(type, "Dispose");
                continue;
            }
            var disposable = resources.SemanticModel?.Compilation.GetSpecialType(SpecialType.System_IDisposable);
            var dispose = disposable?.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault();
            yield return dispose is null ? null : type.FindImplementationForInterfaceMember(dispose) as IMethodSymbol ?? dispose;
        }
    }

    /// <summary>A public instance member with no parameters, on the type, its base types and (for an interface) the interfaces it extends.</summary>
    private static T? FindParameterless<T>(ITypeSymbol type, string name)
        where T : class, ISymbol
    {
        IEnumerable<ITypeSymbol> types = type.TypeKind == TypeKind.Interface
            ? [type, .. type.AllInterfaces]
            : Bases(type);
        foreach (var candidate in types)
        {
            var member = candidate.GetMembers(name).OfType<T>().FirstOrDefault(m =>
                !m.IsStatic && m.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public
                && m switch { IMethodSymbol method => method.Parameters.IsEmpty, IPropertySymbol property => property.Parameters.IsEmpty, _ => true });
            if (member is not null)
                return member;
        }
        return null;

        static IEnumerable<ITypeSymbol> Bases(ITypeSymbol type)
        {
            for (ITypeSymbol? t = type; t is not null; t = t.BaseType)
                yield return t;
        }
    }
}
