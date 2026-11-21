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
        Assert.DoesNotContain("overwrite", request.ToPayload().GetRawText(), StringComparison.OrdinalIgnoreCase);
        var edited = JsonNode.Parse(request.ToPayload().GetRawText())!;
        edited[FirstSaveWriteRequest.ApprovalField]!["title"] = "Part3";
        Assert.Throws<ArgumentException>(() => FirstSaveWriteRequest.Parse(JsonSerializer.SerializeToElement(edited)));
        var unsafeInverse = scope with { Direction = FirstSaveDirection.RestoreUntitled };
        Assert.Throws<ArgumentException>(() => FirstSaveWriteScope.Parse(unsafeInverse.ToPayload()));
    }

    [Fact]
    public void Overwrite_binds_an_exact_closed_current_file_and_a_distinct_retained_inverse_file()
    {
        var raw = JsonNode.Parse(Snippet(UntitledPartFirstSave.Code, "doc:Part2", "new.SLDPRT").GetRawText())!;
        raw["params"]!["overwrite"] = true;
        var request = JsonSerializer.SerializeToElement(raw);
        var inspection = DocumentWriteInspection.Bind(request, CallerInfo.Windows, null);
        var edit = UntitledPartFirstSave.Bind(request, inspection, CallerInfo.Windows)!;
        Assert.True(edit.Overwrite);
        var scope = new FirstSaveWriteScope(new(21, DateTimeOffset.UnixEpoch), edit, FirstSaveDirection.Save);
        Assert.Equal(FirstSaveWriteScope.OverwriteCapability, scope.RequiredCapability);
        var empty = new FirstSaveWritePlan(scope, Guid.NewGuid(), "Part2", 148, true, new string('A', 64), new(1, 2, 0));
        Assert.Throws<ArgumentException>(() => FirstSaveWritePlan.Read(empty.ToJson()));
        var prior = new WriteFileState(new(1, 3, 0), 10, new string('B', 64));
        var approved = empty with { CurrentDisk = prior };
        Assert.Equal(approved, FirstSaveWritePlan.Read(approved.ToJson()));
        var restoring = approved with { Scope = scope with { Direction = FirstSaveDirection.RestoreUntitled,
            PriorChangeId = "c_01M7Y8RWXCNDF2ENQG4FWRFX7Y", PriorLease = Guid.NewGuid(), PriorManifestHash = new string('C', 64) } };
        Assert.Throws<ArgumentException>(() => FirstSaveWritePlan.Read(restoring.ToJson()));
        Assert.Throws<ArgumentException>(() => FirstSaveWritePlan.Read((restoring with { RetainedDestination = prior }).ToJson()));
        var inverse = restoring with { RetainedDestination = prior with { Identity = new(1, 4, 0) } };
        Assert.Equal(inverse, FirstSaveWritePlan.Read(inverse.ToJson()));
        raw["params"]!["overwrite"] = "true";
        Assert.Throws<ArgumentException>(() => UntitledPartFirstSave.Bind(JsonSerializer.SerializeToElement(raw), inspection, CallerInfo.Windows));
    }

    [Fact]
    public void Resume_requires_the_exact_distinct_interrupted_change_and_a_vacant_destination()
    {
        var edit = new UntitledPartFirstSave("Part2", @"C:\Work\Output", "new.SLDPRT", Overwrite: true);
        const string prior = "c_01M7Y8RWXCNDF2ENQG4FWRFX7Y";
        const string interrupted = "c_01M7YYQ2MB520Q8NA4Q7TAEG6G";
        var bound = new FirstSaveResumeBinding(interrupted, new string('B', 64), new string('C', 64));
        var scope = new FirstSaveWriteScope(new(21, DateTimeOffset.UnixEpoch), edit, FirstSaveDirection.ResumeUntitled,
            prior, Guid.NewGuid(), new string('D', 64), bound);
        var native = new WriteFileState(new(1, 3, 0), 10, new string('E', 64));
        var plan = new FirstSaveWritePlan(scope, Guid.NewGuid(), "first-saved.SLDPRT", 49, true, new string('F', 64),
            new(1, 2, 0), RetainedDestination: native);
        Assert.Equal(FirstSaveWriteScope.ResumeCapability, scope.RequiredCapability);
        Assert.Equal(plan, FirstSaveWritePlan.Read(plan.ToJson()));
        Assert.Throws<ArgumentException>(() => FirstSaveWritePlan.Read((plan with { CurrentDisk = native }).ToJson()));
        Assert.Throws<ArgumentException>(() => FirstSaveWriteScope.Parse((scope with { Resume = null }).ToPayload()));
        Assert.Throws<ArgumentException>(() => FirstSaveWriteScope.Parse(
            (scope with { Resume = bound with { InterruptedChangeId = prior } }).ToPayload()));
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
