using System.Reflection;
using Microsoft.CodeAnalysis;

namespace SwAgent.Host.Tests.Query;

/// <summary>
/// A stand-in for an IOperation interface, answering only what the walker asks of one operation:
/// its kind, syntax, type and implicitness. For shapes no C# code produces.
/// </summary>
public class OperationStandIn : DispatchProxy
{
    private OperationKind _kind;
    private SyntaxNode? _syntax;

    /// <summary>A stand-in implementing <paramref name="operationType"/>.</summary>
    internal static IOperation Create(Type operationType, OperationKind kind, SyntaxNode syntax)
    {
        var proxy = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), 2, Type.EmptyTypes)!
            .MakeGenericMethod(operationType, typeof(OperationStandIn))
            .Invoke(null, null)!;
        var standIn = (OperationStandIn)proxy;
        standIn._kind = kind;
        standIn._syntax = syntax;
        return (IOperation)proxy;
    }

    /// <inheritdoc/>
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
    {
        "get_Kind" => _kind,
        "get_Syntax" => _syntax,
        "get_Type" => null,
        "get_IsImplicit" => false,
        "get_Parent" => null,
        _ => throw new NotSupportedException("The stand-in does not answer " + targetMethod?.Name + "."),
    };
}
