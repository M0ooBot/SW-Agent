using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class UntitledPartFirstSaveTests
{
    [Fact]
    public void Binds_only_the_reviewed_target_and_native_leaf()
    {
        var request = Snippet(UntitledPartFirstSave.Code, "doc:Part2", "new.SLDPRT");
        var inspected = DocumentWriteInspection.Bind(request, CallerInfo.Windows, null);
        var bound = UntitledPartFirstSave.Bind(request, inspected, CallerInfo.Windows);
        Assert.Equal(new UntitledPartFirstSave("Part2", @"C:\Work\Output", "new.SLDPRT"), bound);
        Assert.Null(UntitledPartFirstSave.Bind(Snippet("ctx.SetResult(0);", "doc:Part2", "new.SLDPRT"), inspected, CallerInfo.Windows));
    }

    [Theory]
    [InlineData("doc:Part2", "sibling\\new.SLDPRT")]
    [InlineData("doc:Part2", "new.STEP")]
    [InlineData(@"C:\Work\existing.SLDPRT", "new.SLDPRT")]
    public void Refuses_non_native_or_out_of_scope_destinations(string target, string leaf)
    {
        var request = Snippet(UntitledPartFirstSave.Code, target, leaf);
        var inspected = DocumentWriteInspection.Bind(request, CallerInfo.Windows, null);
        Assert.Throws<ArgumentException>(() => UntitledPartFirstSave.Bind(request, inspected, CallerInfo.Windows));
    }

    private static JsonElement Snippet(string code, string target, string fileName) =>
        JsonSerializer.SerializeToElement(new
        {
            code, purpose = "First save of the untitled part", effects = "writes-new-files",
            targets = new[] { target }, outputFolder = @"C:\Work\Output", @params = new { fileName },
        });
}
