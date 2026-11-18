using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SymbolComparer = Microsoft.CodeAnalysis.SymbolEqualityComparer;

namespace SwAgent.Host.Query;

/// <summary>
/// Refuses a query whose types are too large once expanded (<see cref="QueryLimits.MaxTypeSize"/>):
/// tuples, anonymous types, generic arguments and array elements are counted as nested trees, not
/// as the shared definitions they are, because that is how they are written into metadata. Every
/// value's type in the bound body is measured, and every local's, parameter's and return type.
/// Counting stops just past the limit and each distinct type is measured once, so the check is
/// cheap whatever the types are.
/// </summary>
internal static class TypeSizeCheck
{
    /// <summary>The largest expanded type size in the body, counted up to just past <paramref name="limit"/>.</summary>
    /// <param name="root">The bound body of <c>Run()</c>.</param>
    /// <param name="limit">The limit.</param>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>The size of the largest type, at most <paramref name="limit"/> + 1.</returns>
    internal static int Largest(IOperation root, int limit, CancellationToken cancellationToken)
    {
        var sizes = new Dictionary<ITypeSymbol, int>(SymbolComparer.IncludeNullability);
        var largest = 0;
        var pending = new Stack<IOperation>();
        pending.Push(root);
        while (pending.Count > 0 && largest <= limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = pending.Pop();
            foreach (var type in TypesOf(operation))
                largest = Math.Max(largest, Size(type, limit, sizes));
            foreach (var child in operation.ChildOperations)
                pending.Push(child);
        }
        return largest;
    }

    /// <summary>The types an operation carries: its value's, and those of what it declares.</summary>
    private static IEnumerable<ITypeSymbol?> TypesOf(IOperation operation)
    {
        yield return operation.Type;
        switch (operation)
        {
            case IVariableDeclaratorOperation declarator:
                yield return declarator.Symbol.Type;
                break;
            case IAnonymousFunctionOperation function:
                foreach (var type in Signature(function.Symbol))
                    yield return type;
                break;
            case ILocalFunctionOperation function:
                foreach (var type in Signature(function.Symbol))
                    yield return type;
                break;
        }

        static IEnumerable<ITypeSymbol> Signature(IMethodSymbol method) =>
            method.Parameters.Select(p => p.Type).Append(method.ReturnType);
    }

    /// <summary>A type's expanded size, counted up to just past <paramref name="limit"/>.</summary>
    private static int Size(ITypeSymbol? type, int limit, Dictionary<ITypeSymbol, int> sizes)
    {
        if (type is null)
            return 0;
        if (sizes.TryGetValue(type, out var known))
            return known;
        long total = 1;
        foreach (var part in Parts(type))
        {
            total += Size(part, limit, sizes);
            if (total > limit)
                break;
        }
        var size = (int)Math.Min(total, limit + 1L);
        sizes[type] = size;
        return size;
    }

    /// <summary>The types nested in a type: tuple elements, anonymous-type properties, type arguments (of containing types too), array elements.</summary>
    private static IEnumerable<ITypeSymbol> Parts(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                yield return array.ElementType;
                break;
            case INamedTypeSymbol { IsTupleType: true } tuple:
                foreach (var element in tuple.TupleElements)
                    yield return element.Type;
                break;
            case INamedTypeSymbol { IsAnonymousType: true } anonymous:
                foreach (var property in anonymous.GetMembers().OfType<IPropertySymbol>())
                    yield return property.Type;
                break;
            case INamedTypeSymbol named:
                for (var t = named; t is not null; t = t.ContainingType)
                {
                    foreach (var argument in t.TypeArguments)
                        yield return argument;
                }
                break;
        }
    }
}
