using SolidWorks.Interop.sldworks;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// The unrestricted preflight's ownership read skips the attached session's component walk only when classification cannot
/// read it: every declared target classifies the same with and without the walk.
/// </summary>
public sealed class UnrestrictedOwnershipWalkTests
{
    private const string Visible = @"C:\Work\visible.SLDPRT";
    private const string Loaded = @"C:\Work\loaded.SLDPRT";
    private const string Hidden = @"C:\Work\hidden.SLDPRT";
    private const string Foreign = @"C:\Work\foreign.SLDPRT";
    private const string Assembly = @"C:\Work\top.SLDASM";

    public interface IAssemblyModel : ModelDoc2, AssemblyDoc;

    [Theory]
    [InlineData(false, Visible)]
    [InlineData(false, Visible, Assembly, "doc:Untitled1")]
    [InlineData(true, Loaded)]
    [InlineData(true, Hidden)]
    [InlineData(true, Visible, Loaded)]
    [InlineData(true, Foreign)]
    public void Every_target_classifies_the_same_and_only_visible_targets_skip_the_walk(bool walks, params string[] targets)
    {
        var walked = 0;
        var component = StandIn.Create<Component2>(("IsSuppressed", _ => false),
            ("GetModelDoc2", _ => StandIn.Create<ModelDoc2>(("GetPathName", _ => Loaded))));
        var assembly = StandIn.Create<IAssemblyModel>(("GetPathName", _ => Assembly), ("GetTitle", _ => "top.SLDASM"),
            ("get_Visible", _ => true), ("GetSaveFlag", _ => false), ("GetComponents", _ =>
            {
                walked++;
                return new object[] { component };
            }));
        object[] documents = [assembly, Part(Visible, true), Part(Loaded, false), Part(Hidden, false), Part("", true)];
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => documents), ("GetDocumentCount", _ => documents.Length));
        var peer = new WriteOwnership.Inventory(11, DateTimeOffset.UnixEpoch, [new(Foreign, "foreign.SLDPRT", true)], [], [], []);

        var full = WriteOwnership.Read(app, 10, DateTimeOffset.UnixEpoch);
        walked = 0;
        var short_ = WriteOwnership.Read(app, 10, DateTimeOffset.UnixEpoch, classifying: targets);

        Assert.Equal(walks ? 1 : 0, walked);
        Assert.Equal(DocumentWritePreflight.Classify(targets, 10, [full, peer], []),
            DocumentWritePreflight.Classify(targets, 10, [short_, peer], []));
    }

    private static ModelDoc2 Part(string path, bool visible) => StandIn.Create<ModelDoc2>(("GetPathName", _ => path),
        ("GetTitle", _ => path.Length == 0 ? "Untitled1" : Path.GetFileName(path)), ("get_Visible", _ => visible), ("GetSaveFlag", _ => false));
}
