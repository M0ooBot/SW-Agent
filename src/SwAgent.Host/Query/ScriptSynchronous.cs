using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SwAgent.Host.Query;

/// <summary>
/// Rejects direct references to standard background dispatch APIs in trusted scripts.
/// This is a contract check, not a sandbox or a guarantee about indirect calls.
/// </summary>
internal static class ScriptSynchronous
{
    private static readonly (string Type, string[] Members)[] DispatchApis =
    [
        ("System.Threading.Tasks.Task", ["Run", "RunSynchronously", "Start", "ContinueWith", "Delay"]),
        ("System.Threading.Tasks.Task`1", ["Start", "ContinueWith"]),
        ("System.Threading.Tasks.TaskFactory", ["StartNew", "ContinueWhenAll", "ContinueWhenAny"]),
        ("System.Threading.Tasks.TaskFactory`1", ["StartNew", "ContinueWhenAll", "ContinueWhenAny"]),
        ("System.Threading.Thread", ["Start", "UnsafeStart"]),
        ("System.Threading.ThreadPool", ["QueueUserWorkItem", "UnsafeQueueUserWorkItem", "RegisterWaitForSingleObject", "UnsafeRegisterWaitForSingleObject"]),
        ("System.Threading.Tasks.Parallel", ["For", "ForEach", "ForEachAsync", "Invoke"]),
        ("System.Linq.ParallelEnumerable", ["AsParallel"]),
        ("System.Threading.SynchronizationContext", ["Post"]),
        ("System.Threading.CancellationTokenSource", ["CancelAfter", "CancelAsync", ".ctor"]),
        ("System.Threading.Timer", [".ctor", "Change"]),
        ("System.Timers.Timer", ["Start", "set_Enabled"]),
        ("System.ComponentModel.BackgroundWorker", ["RunWorkerAsync"]),
    ];

    internal static QueryProblem? FindDispatch(IOperation body, Compilation compilation, CancellationToken cancel)
    {
        var targets = new Dictionary<INamedTypeSymbol, string[]>(SymbolEqualityComparer.Default);
        foreach (var (typeName, members) in DispatchApis)
        {
            if (compilation.GetTypeByMetadataName(typeName) is { } type)
                targets.Add(type, members);
        }

        var cancellationSource = compilation.GetTypeByMetadataName("System.Threading.CancellationTokenSource");
        var pending = new Stack<IOperation>();
        pending.Push(body);
        while (pending.TryPop(out var operation))
        {
            cancel.ThrowIfCancellationRequested();
            var method = operation switch
            {
                IInvocationOperation call => call.TargetMethod,
                IMethodReferenceOperation reference => reference.Method,
                IObjectCreationOperation creation => creation.Constructor,
                ISimpleAssignmentOperation { Target: IPropertyReferenceOperation prop } => prop.Property.SetMethod,
                _ => null,
            };
            if (method is not null
                && targets.TryGetValue(method.ContainingType.OriginalDefinition, out var members)
                && members.Contains(method.Name, StringComparer.Ordinal)
                // The parameterless cancellation source has no timer.
                && !(method.MethodKind == MethodKind.Constructor && method.Parameters.Length == 0
                    && SymbolEqualityComparer.Default.Equals(method.ContainingType, cancellationSource)))
            {
                var name = method.MethodKind == MethodKind.Constructor
                    ? "new " + method.ContainingType.Name
                    : method.ContainingType.Name + "." + method.Name;
                var (line, column) = QuerySource.Locate(operation.Syntax.GetLocation(), CompileContract.Script);
                return new QueryProblem(name,
                    $"Scripts run synchronously on the SolidWorks thread and cannot use {name} to schedule work.",
                    line, column);
            }
            foreach (var child in operation.ChildOperations.Reverse())
                pending.Push(child);
        }
        return null;
    }
}
