using System.Reflection;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Tests.Query;
using Xunit;

namespace SwAgent.Host.Tests;

/// <summary>
/// SPEC/01 §8.1: every <c>Kit.Read</c> method returns a fresh collection, or an immutable one, on
/// each call. A query can downcast the <see cref="IReadOnlyList{T}"/> it gets and change it through
/// allowlisted members; that must not change what the next call sees. Checked with a query, as an
/// agent would write it, against a stand-in SolidWorks (no SolidWorks needed).
/// </summary>
public sealed class KitReaderFreshnessTests : IDisposable
{
    private static readonly string[] PropertyNames = ["Material"];
    private static readonly string[] ConfigurationNames = ["Default"];
    private static readonly string[] Dependencies = ["b", @"C:\Work\b.SLDPRT"];
    private readonly string _folder = Directory.CreateTempSubdirectory("SwAgentKitFresh").FullName;

    [Fact]
    public void A_query_that_changes_what_one_read_returned_does_not_change_the_next_read()
    {
        var part = Path.Combine(_folder, "a.SLDPRT");
        File.WriteAllText(part, "");
        var code = """
            var p = (SwPath)@"PART";
            var counts = new List<int>();
            var d = Read.OpenDocuments();
            if (d is List<DocInfo> dl) dl.Clear();
            counts.Add(Read.OpenDocuments().Count);
            var r = Read.References(p);
            if (r is List<RefInfo> rl) rl.Clear();
            counts.Add(Read.References(p).Count);
            var f = Read.FeatureTree(p);
            if (f is List<FeatureInfo> fl) fl.Add(new FeatureInfo("added", "by the query", false, 0, 0));
            counts.Add(Read.FeatureTree(p).Count);
            var pr = Read.Properties(p);
            if (pr is List<PropInfo> pl) pl.Clear();
            counts.Add(Read.Properties(p).Count);
            var c = Read.Configurations(p);
            if (c is List<ConfigInfo> cl) cl.Clear();
            counts.Add(Read.Configurations(p).Count);
            return counts;
            """.Replace("PART", part, StringComparison.Ordinal);

        Assert.Equal("[1, 1, 0, 1, 1]", Queries.Run(code, new StandInRuntime(StandInSolidWorks(part))));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>One part open (read in place), with one reference, no features, one property and one configuration.</summary>
    private static ISldWorks StandInSolidWorks(string part)
    {
        var configuration = StandIn.Create<Configuration>(("IsDerived", _ => false));
        var manager = StandIn.Create<CustomPropertyManager>(
            ("GetNames", _ => PropertyNames),
            ("Get6", args =>
            {
                args[2] = "Steel";
                args[3] = "Steel";
                args[4] = false;
                args[5] = false;
                return 0;
            }));
        var extension = StandIn.Create<ModelDocExtension>(("get_CustomPropertyManager", _ => manager));
        var doc = StandIn.Create<ModelDoc2>(
            ("GetPathName", _ => part),
            ("GetTitle", _ => "a.SLDPRT"),
            ("GetType", _ => 1), // swDocPART
            ("get_Visible", _ => true),
            ("GetSaveFlag", _ => false),
            ("get_ConfigurationManager", _ => null),
            ("FirstFeature", _ => null),
            ("get_Extension", _ => extension),
            ("GetConfigurationNames", _ => ConfigurationNames),
            ("GetConfigurationByName", _ => configuration));
        return StandIn.Create<ISldWorks>(
            ("get_ActiveDoc", _ => null),
            ("GetDocuments", _ => new object[] { doc }),
            ("GetDocumentDependencies2", _ => Dependencies));
    }

    /// <summary>A Kit runtime over a stand-in SolidWorks.</summary>
    private sealed class StandInRuntime(ISldWorks app) : IKitRuntime
    {
        public ISldWorks App { get; } = app;

        public CancellationToken Cancel => TestContext.Current.CancellationToken;

        public CallerContext Caller => CallerContext.Windows;

        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw new InvalidOperationException("The stand-in has every document open.");
    }
}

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
        return _answers.TryGetValue(targetMethod.Name, out var answer)
            ? answer(args ?? [])
            : throw new NotSupportedException($"The stand-in does not answer {targetMethod.DeclaringType?.Name}.{targetMethod.Name}.");
    }
}
