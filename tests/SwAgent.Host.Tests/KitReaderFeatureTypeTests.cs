using SolidWorks.Interop.sldworks;
using SwAgent.Host.Tests.Query;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests;

/// <summary>
/// <c>Read.FeatureTree</c>'s type names. SolidWorks 2026 answers <c>GetTypeName2</c> with
/// <c>ICE</c> for every cut-extrude and for extrudes after the first (first Smoke run,
/// 2026-11-18), where <c>GetTypeName</c> still says <c>Cut</c> or <c>Boss</c>; the tree reports
/// <c>Cut</c> and <c>Extrusion</c>, so an agent can tell a cut from a boss, every boss reads the
/// same, and a filter for "cut" finds a cut.
/// </summary>
public sealed class KitReaderFeatureTypeTests : IDisposable
{
    private static readonly bool[] NotSuppressed = [false];
    private readonly string _folder = Directory.CreateTempSubdirectory("SwAgentKitTypes").FullName;

    [Fact]
    public void A_feature_SolidWorks_calls_ICE_is_reported_by_its_older_type_name()
    {
        var part = PartFile();
        var code = $"Read.FeatureTree(@\"{part}\").Select(f => f.Name + \":\" + f.Type)";

        Assert.Equal("[Boss-Extrude1:Extrusion, Boss-Extrude2:Extrusion, Hole:Cut, Plane1:RefPlane]", Queries.Run(code, Runtime(part)));
    }

    [Fact]
    public void A_filter_finds_a_cut_SolidWorks_calls_ICE_by_its_type()
    {
        var part = PartFile();
        var code = $"Read.FeatureTree(@\"{part}\", \"cut\").Select(f => f.Name)";

        Assert.Equal("[Hole]", Queries.Run(code, Runtime(part)));
    }

    [Fact]
    public void An_invisible_existing_target_must_go_through_the_worker_hidden_open_gate()
    {
        var part = PartFile();
        var code = $"Read.FeatureTree(@\"{part}\").Select(f => f.Name)";

        var error = Assert.Throws<InvalidOperationException>(() => Queries.Run(code, Runtime(part, visible: false)));

        Assert.Contains("stand-in has every document open", error.Message, StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string PartFile()
    {
        var part = Path.Combine(_folder, "a.SLDPRT");
        File.WriteAllText(part, "");
        return part;
    }

    /// <summary>One part open, whose tree is two extrudes, a cut and a plane, as SolidWorks 2026 names them.</summary>
    private static StandInRuntime Runtime(string part, bool visible = true)
    {
        Feature? next = null;
        foreach (var (name, typeName2, typeName) in new[]
        {
            ("Plane1", "RefPlane", "RefPlane"),
            ("Hole", "ICE", "Cut"),
            ("Boss-Extrude2", "ICE", "Boss"),
            ("Boss-Extrude1", "Extrusion", "Extrusion"),
        })
        {
            var after = next;
            next = StandIn.Create<Feature>(
                ("get_Name", _ => name),
                ("GetTypeName2", _ => typeName2),
                ("GetTypeName", _ => typeName),
                ("IsSuppressed2", _ => NotSuppressed),
                ("GetErrorCode2", args =>
                {
                    args[0] = false;
                    return 0;
                }),
                ("GetNextFeature", _ => after));
        }
        var first = next;
        var doc = StandIn.Create<ModelDoc2>(
            ("GetPathName", _ => part),
            ("get_Visible", _ => visible),
            ("GetTitle", _ => "a.SLDPRT"),
            ("FirstFeature", _ => first));
        return new StandInRuntime(StandIn.Create<ISldWorks>(("GetDocuments", _ => new object[] { doc })));
    }
}
