using System.Reflection;

namespace SwAgent.Host.Tests.Support;

/// <summary>An interface answered by name (a stand-in for a SolidWorks interop object); anything else throws.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
internal class StandIn : DispatchProxy
#pragma warning restore CA1852
{
    private Dictionary<string, Func<object?[], object?>> _answers = new(StringComparer.Ordinal);

    public static T Create<T>(params (string Member, Func<object?[], object?> Answer)[] answers)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, StandIn>();
        ((StandIn)(object)proxy)._answers = answers.ToDictionary(a => a.Member, a => a.Answer, StringComparer.Ordinal);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (_answers.TryGetValue(targetMethod.Name, out var answer))
            return answer(args ?? []);
        // Subscribing to a document's or the application's events is accepted; a stand-in raises none.
        return targetMethod.Name.StartsWith("add_", StringComparison.Ordinal) || targetMethod.Name.StartsWith("remove_", StringComparison.Ordinal)
            ? null
            : throw new NotSupportedException($"The stand-in does not answer {targetMethod.DeclaringType?.Name}.{targetMethod.Name}.");
    }
}
