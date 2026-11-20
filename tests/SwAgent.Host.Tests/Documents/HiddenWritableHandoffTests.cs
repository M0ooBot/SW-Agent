using SolidWorks.Interop.sldworks;
using SwAgent.Host.Documents;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Documents;

public sealed class HiddenWritableHandoffTests
{
    [Theory]
    [InlineData(false, true, "leftReadOnly")]
    [InlineData(true, true, "leftReadOnly")]
    [InlineData(true, false, "madeWritable")]
    public void The_handoff_reports_the_read_back_state(bool apiAnswer, bool stillReadOnly, string kind)
    {
        const string path = @"C:\Work\part.SLDPRT";
        var reads = 0;
        var model = StandIn.Create<ModelDoc2>(
            ("GetPathName", _ => path),
            ("get_Visible", _ => true),
            ("IsOpenedReadOnly", _ => ++reads <= 2 || stillReadOnly),
            ("SetReadOnlyState", args =>
            {
                Assert.False(Assert.IsType<bool>(args[0]));
                return apiAnswer;
            }));
        var app = StandIn.Create<ISldWorks>(("GetOpenDocumentByName", args =>
        {
            Assert.Equal(path, args[0]);
            return model;
        }));

        var host = new SldWorksHiddenDocHost(app, 1, DateTimeOffset.UnixEpoch);
        using var original = host.Identify(model);
        var finding = host.ReturnWritable(path, original);

        Assert.NotNull(finding);
        Assert.Equal(kind, finding.Kind);
        Assert.Equal(3, reads);
    }
    [Fact]
    public void A_document_that_became_read_only_after_capture_is_not_made_writable()
    {
        const string path = @"C:\Work\part.SLDPRT";
        var observed = false;
        var model = StandIn.Create<ModelDoc2>(
            ("GetPathName", _ => path),
            ("get_Visible", _ => true),
            ("IsOpenedReadOnly", _ => observed),
            ("SetReadOnlyState", _ => throw new InvalidOperationException("The user's read-only state must be preserved.")));
        var app = StandIn.Create<ISldWorks>(("GetOpenDocumentByName", _ => model));
        var host = new SldWorksHiddenDocHost(app, 1, DateTimeOffset.UnixEpoch);
        using var original = host.Identify(model);

        observed = true;
        var finding = host.ReturnWritable(path, original);

        Assert.Equal("leftReadOnly", finding!.Kind);
        Assert.Contains("initial hidden load", finding.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_same_path_replacement_is_never_made_writable()
    {
        const string path = @"C:\Work\part.SLDPRT";
        var originalModel = StandIn.Create<ModelDoc2>(("IsOpenedReadOnly", _ => true));
        var replacement = StandIn.Create<ModelDoc2>(
            ("GetPathName", _ => path),
            ("get_Visible", _ => true),
            ("IsOpenedReadOnly", _ => true),
            ("SetReadOnlyState", _ => throw new InvalidOperationException("A replacement must not be modified.")));
        var app = StandIn.Create<ISldWorks>(("GetOpenDocumentByName", _ => replacement));
        var host = new SldWorksHiddenDocHost(app, 1, DateTimeOffset.UnixEpoch);
        using var original = host.Identify(originalModel);

        Assert.False(host.Matches(path, original));
        var finding = host.ReturnWritable(path, original);

        Assert.Equal("leftReadOnly", finding!.Kind);
        Assert.Contains("original hidden document", finding.Detail, StringComparison.Ordinal);
    }

}
