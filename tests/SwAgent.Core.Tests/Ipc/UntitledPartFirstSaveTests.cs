using System.Text.Json;
using System.Text.Json.Nodes;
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
        Assert.Null(UntitledPartFirstSave.Bind(Snippet("""ctx.SetResult(ctx.Params.GetString("fileName"));""", "doc:Part2", "new.SLDPRT"),
            inspected, CallerInfo.Windows));
    }

    [Fact]
    public void The_first_save_confirmation_binds_the_exact_direction_and_output_ownership()
    {
        var edit = new UntitledPartFirstSave("Part2", @"C:\Work\Output", "new.SLDPRT");
        var scope = new FirstSaveWriteScope(new(21, DateTimeOffset.UnixEpoch), edit, FirstSaveDirection.Save);
        var plan = new FirstSaveWritePlan(scope, Guid.NewGuid(), "Part2", 148, true, new string('A', 64), new(1, 2, 0), null);
        var request = new FirstSaveWriteRequest("c_01M7Y8RWXCNDF2ENQG4FWRFX7Y", "session", Guid.NewGuid().ToString("N"),
            plan.ComputeHash(), plan);
        Assert.Equal(request, FirstSaveWriteRequest.Parse(request.ToPayload()));
        var edited = JsonNode.Parse(request.ToPayload().GetRawText())!;
        edited[FirstSaveWriteRequest.ApprovalField]!["title"] = "Part3";
        Assert.Throws<ArgumentException>(() => FirstSaveWriteRequest.Parse(JsonSerializer.SerializeToElement(edited)));
        var unsafeInverse = scope with { Direction = FirstSaveDirection.RestoreUntitled };
        Assert.Throws<ArgumentException>(() => FirstSaveWriteScope.Parse(unsafeInverse.ToPayload()));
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
