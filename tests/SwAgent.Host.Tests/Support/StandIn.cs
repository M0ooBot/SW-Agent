using System.Reflection;

namespace SwAgent.Host.Tests.Support;

/// <summary>An interface answered by name (a stand-in for a SolidWorks interop object); anything else throws.</summary>
#pragma warning disable CA1852 // DispatchProxy derives from it at run time.
internal class StandIn : DispatchProxy
#pragma warning restore CA1852
{
    /// <summary>The preferences DocumentUnits reads (swUserPreferenceIntegerValue_e), by their numbers.</summary>
    internal static readonly HashSet<int> UnitSettingIds =
        [263, 47, 49, 254, 51, 52, 258, 259, 260, 261, 48, 50, 255, 256, 257, 262, 332, 333, 334, 335, 336, 337, 338, 522];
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
        // Every comparison of open documents reads their unit settings: a stand-in that does not set them has one value for all.
        // Any other preference is one the test has to set.
        if (targetMethod.Name == "GetUserPreferenceInteger" && args is [int id, ..] && UnitSettingIds.Contains(id))
            return 0;
        // Subscribing to a document's or the application's events is accepted; a stand-in raises none.
        return targetMethod.Name.StartsWith("add_", StringComparison.Ordinal) || targetMethod.Name.StartsWith("remove_", StringComparison.Ordinal)
            ? null
            : throw new NotSupportedException($"The stand-in does not answer {targetMethod.DeclaringType?.Name}.{targetMethod.Name}.");
    }
}
