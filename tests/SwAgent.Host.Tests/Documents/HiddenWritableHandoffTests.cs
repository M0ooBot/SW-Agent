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
            ("IsOpenedReadOnly", _ => ++reads == 1 || stillReadOnly),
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

        var finding = new SldWorksHiddenDocHost(app, 1, DateTimeOffset.UnixEpoch).ReturnWritable(path);

        Assert.NotNull(finding);
        Assert.Equal(kind, finding.Kind);
        Assert.Equal(2, reads);
    }
}
