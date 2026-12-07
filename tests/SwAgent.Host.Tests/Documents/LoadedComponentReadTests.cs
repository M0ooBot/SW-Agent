using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Query;
using SwAgent.Host.Tests.Support;
using SwHiddenOpen;
using Xunit;

namespace SwAgent.Host.Tests.Documents;

public sealed class LoadedComponentReadTests
{
    private const string PartPath = @"C:\Work\borrowed.SLDPRT";
    private const string AssemblyPath = @"C:\Work\owner.SLDASM";
    private const string DrawingPath = @"C:\Work\owner.SLDDRW";
    private readonly (int Pid, DateTimeOffset Started) _identity = (System.Environment.ProcessId, DateTimeOffset.UtcNow);
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;
    private static SwPath Part => SwPath.From(PartPath, CallerContext.Windows);

    [Fact]
    public void An_invisible_resolved_component_is_read_under_a_claim_then_left_open()
    {
        var model = Model(visible: false);
        var host = Host(model, Assembly(Component(model, swComponentSuppressionState_e.swComponentResolved)));
        var hidden = Hidden(host, out var journal);
        var borrowed = hidden.TryWithLoadedComponent(Part, document =>
        {
            Assert.Same(model, document);
            using var gate = HiddenOpenLock.Enter(_identity, _ => { }, Cancel);
            Assert.Contains(Part.Name, gate.ActiveNames());
            return 42;
        }, Cancel, out var result);

        Assert.True(borrowed);
        Assert.Equal(42, result);
        Assert.Empty(journal.Entries);
        using var cleanupGate = HiddenOpenLock.Enter(_identity, _ => { }, Cancel);
        Assert.Empty(cleanupGate.ActiveNames());
    }

    [Fact]
    public void Borrowing_stops_at_the_first_exact_resolved_model()
    {
        var model = Model(visible: false);
        var unrelatedComponent = StandIn.Create<Component2>();
        var unrelatedAssembly = StandIn.Create<IAssemblyModel>();
        var owner = Assembly([Component(model, swComponentSuppressionState_e.swComponentResolved), unrelatedComponent]);
        var hidden = Hidden(Host(model, owner, unrelatedAssembly), out _);

        Assert.True(hidden.TryWithLoadedComponent(Part, document => ReferenceEquals(model, document), Cancel, out var same));
        Assert.True(same);
    }

    [Theory]
    [InlineData("visible")]
    [InlineData("drawing-only")]
    [InlineData("invisible-owner")]
    [InlineData("own-hidden-open")]
    [InlineData("unrelated-invisible")]
    public void Other_models_are_not_borrowed(string source)
    {
        var model = Model(visible: source == "visible");
        var owner = source switch
        {
            "visible" => Assembly(Component(model, swComponentSuppressionState_e.swComponentFullyResolved)),
            "drawing-only" => StandIn.Create<IDrawingModel>(
                ("get_Visible", _ => true), ("GetPathName", _ => DrawingPath)),
            "invisible-owner" => Assembly(Component(model, swComponentSuppressionState_e.swComponentFullyResolved), visible: false),
            "own-hidden-open" => Assembly(Component(Model(visible: false, path: @"C:\Work\another.SLDPRT"),
                swComponentSuppressionState_e.swComponentFullyResolved)),
            _ => null,
        };
        var hidden = Hidden(Host(model, owner), out _);
        Assert.False(hidden.TryWithLoadedComponent<int>(Part, _ => throw new InvalidOperationException("No model should be borrowed."),
            Cancel, out _));
    }

    [Fact]
    public void A_peer_claim_prevents_borrowing_a_resolved_component()
    {
        var model = Model(visible: false);
        var hidden = Hidden(Host(model, Assembly(Component(model, swComponentSuppressionState_e.swComponentResolved))), out _);
        using var peer = new HiddenOpenClaim();
        using (var gate = HiddenOpenLock.Enter(_identity, _ => { }, Cancel))
            peer.Acquire(gate, [PartPath]);

        var error = Assert.Throws<HiddenOpenBusyException>(() => hidden.TryWithLoadedComponent(Part, _ => 0, Cancel, out _));
        Assert.Contains("in use by another SolidWorks hidden read", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_lightweight_component_is_refused_with_the_owning_assembly_visible_or_not(bool visible)
    {
        // SPEC/11 S0d: opening the file would resolve the component, whichever open assembly holds it.
        var owner = Assembly(Component(null, swComponentSuppressionState_e.swComponentLightweight), visible);
        var hidden = Hidden(Host(owner), out _);
        var error = Assert.Throws<LightweightComponentException>(() => hidden.TryWithLoadedComponent(Part, _ => 0, Cancel, out _));
        Assert.Contains("loaded lightweight", error.Message, StringComparison.Ordinal);
        Assert.Contains(AssemblyPath, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("query", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SwAgent.Core.Safety.SafetyRules.ScopeReadLightweight, SwAgent.Core.Safety.SafetyRules.RuleOf(error));
        Assert.Equal(SwAgent.Core.Errors.ErrorCode.PreflightFailed, JobErrors.Classify(error, false, false).Code);
    }

    [Fact]
    public void An_assembly_without_lightweight_components_is_not_walked()
    {
        var walked = false;
        var owner = StandIn.Create<IAssemblyModel>(("get_Visible", _ => true), ("GetPathName", _ => AssemblyPath),
            ("GetLightWeightComponentCount", _ => 0), ("GetComponents", _ => { walked = true; return Array.Empty<object>(); }));
        Assert.Null(Host(owner).LightweightHolder([PartPath]));
        Assert.False(walked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Kit_feature_reads_use_the_existing_visible_window_or_the_borrowed_component(bool visible)
    {
        var model = Model(visible);
        var app = App(model, Assembly(Component(model, swComponentSuppressionState_e.swComponentResolved)));
        var runtime = new JobKitRuntime(() => app, CallerContext.Windows,
            sw => Hidden(new SldWorksHiddenDocHost(sw, _identity.Pid, _identity.Started), out _), Cancel);
        Assert.Equal("0", Queries.Run("""Read.FeatureTree(@"C:\Work\borrowed.SLDPRT").Count""", runtime));
    }

    private SldWorksHiddenDocHost Host(params ModelDoc2?[] documents) => new(App(documents), _identity.Pid, _identity.Started);

    private static ISldWorks App(params ModelDoc2?[] documents) =>
        StandIn.Create<ISldWorks>(("GetDocuments", _ => documents.OfType<ModelDoc2>().ToArray()));

    private static HiddenDoc<ModelDoc2> Hidden(SldWorksHiddenDocHost host, out RecordingJournal journal)
    {
        journal = new RecordingJournal([]);
        return new(host, journal, new(), new(), new TestLog(), TimeProvider.System);
    }

    private static ModelDoc2 Model(bool visible, string path = PartPath) => StandIn.Create<ModelDoc2>(
        ("get_Visible", _ => visible), ("GetPathName", _ => path), ("FirstFeature", _ => null));

    private static Component2 Component(ModelDoc2? model, swComponentSuppressionState_e state) => StandIn.Create<Component2>(
        ("GetModelDoc2", _ => model), ("GetPathName", _ => PartPath), ("IsSuppressed", _ => false),
        ("GetSuppression2", _ => (int)state));

    private static ModelDoc2 Assembly(Component2 component, bool visible = true) => Assembly([component], visible);

    private static ModelDoc2 Assembly(Component2[] components, bool visible = true) => StandIn.Create<IAssemblyModel>(
        ("get_Visible", _ => visible), ("GetPathName", _ => AssemblyPath), ("GetComponents", _ => components),
        ("GetLightWeightComponentCount", _ => components.Count(component =>
            component.GetSuppression2() is (int)swComponentSuppressionState_e.swComponentLightweight or
                (int)swComponentSuppressionState_e.swComponentFullyLightweight)));
}

internal interface IAssemblyModel : ModelDoc2, AssemblyDoc;
internal interface IDrawingModel : ModelDoc2, DrawingDoc;
