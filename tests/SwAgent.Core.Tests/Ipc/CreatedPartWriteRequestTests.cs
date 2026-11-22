using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class CreatedPartWriteRequestTests
{
    [Fact]
    public void Only_the_exact_targetless_part_body_is_bound()
    {
        var approved = Snippet(CreatedPartWriteScope.Code, "part", []);
        var assembly = Snippet(CreatedPartWriteScope.Code, "assembly", []);
        var target = Snippet(CreatedPartWriteScope.Code, "part", ["doc:Existing"]);
        var extra = Snippet(CreatedPartWriteScope.Code + " ctx.Document.Save3(0, ref e, ref w);", "part", []);
        Assert.True(CreatedPartWriteScope.Accepts(approved, Inspect(approved)));
        Assert.False(CreatedPartWriteScope.Accepts(assembly, Inspect(assembly)));
        Assert.True(CreatedPartWriteScope.Accepts(assembly, Inspect(assembly), allowOtherTypes: true));
        Assert.False(CreatedPartWriteScope.Accepts(target, Inspect(target)));
        Assert.False(CreatedPartWriteScope.Accepts(extra, Inspect(extra)));
    }

    [Theory]
    [InlineData("assembly", "drawing")]
    [InlineData("drawing", "assembly")]
    public void Typed_scope_is_bound_in_the_plan_and_receipt(string kind, string other)
    {
        var scope = new CreatedPartWriteScope(new(42, DateTimeOffset.UnixEpoch), Kind: kind);
        Assert.Equal(CreatedPartWriteScope.OtherTypesCapability, scope.RequiredCapability);
        Assert.Equal(scope, CreatedPartWriteScope.Parse(scope.ToPayload()));
        var plan = new CreatedPartWritePlan(scope, Guid.NewGuid(), "template", false,
            TemplateFile: @"C:\Templates\default", TemplateState: new(new(1, 2, 4), 24, new string('A', 64)));
        var altered = plan with { Scope = scope with { Kind = other } };
        Assert.NotEqual(plan.ComputeHash(), altered.ComputeHash());
        Assert.Throws<ArgumentException>(() => CreatedPartWriteScope.Parse((scope with { Kind = "part" }).ToPayload()));
    }

    [Fact]
    public void An_untitled_close_approval_binds_the_exact_lease_and_observed_state()
    {
        var scope = new CreatedPartWriteScope(new(42, DateTimeOffset.UnixEpoch),
            "c_01M7Y8AA3Y6ASY1TV5N3MY9Y68", Guid.NewGuid());
        var plan = new CreatedPartWritePlan(scope, Guid.NewGuid(), "Renamed", true, new string('A', 64), 42);
        var intent = new CreatedPartWriteRequest("c_01M7Y8RWXCNDF2ENQG4FWRFX7Y", "session",
            Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        Assert.Equal(intent, CreatedPartWriteRequest.Parse(intent.ToPayload()));
        var edited = JsonNode.Parse(intent.ToPayload().GetRawText())!;
        edited[CreatedPartWriteRequest.ApprovalField]!["stamp"] = 43;
        Assert.Throws<ArgumentException>(() => CreatedPartWriteRequest.Parse(JsonSerializer.SerializeToElement(edited)));
        var mixed = scope with { PriorManifestHash = new string('A', 64) };
        Assert.Throws<ArgumentException>(() => CreatedPartWriteScope.Parse(mixed.ToPayload()));
    }

    [Fact]
    public void Qualified_assembly_creation_requires_an_independent_template_digest()
    {
        var scope = new CreatedPartWriteScope(new(42, DateTimeOffset.UnixEpoch), Kind: "assembly", QualifiedAssembly: true);
        var digest = new string('A', 64);
        var plan = new CreatedPartWritePlan(scope, Guid.NewGuid(), "template", false,
            TemplateFile: @"C:\Templates\default", TemplateState: new(new(1, 2, 4), 24, digest),
            TemplateQualification: digest);
        Assert.Equal(CreatedPartWriteScope.QualifiedAssemblyCapability, scope.RequiredCapability);
        Assert.Equal(plan, CreatedPartWritePlan.Read(plan.ToJson()));
        Assert.Throws<ArgumentException>(() => CreatedPartWritePlan.Read((plan with { TemplateQualification = null }).ToJson()));
        Assert.Throws<ArgumentException>(() => CreatedPartWriteScope.Parse((scope with { Kind = "drawing" }).ToPayload()));
    }

    [Fact]
    public void Qualified_part_binds_the_independent_template_and_accepts_only_a_clean_undo()
    {
        var scope = new CreatedPartWriteScope(new(42, DateTimeOffset.UnixEpoch), QualifiedPart: true);
        var digest = new string('A', 64);
        var template = new CreatedPartWritePlan(scope, Guid.NewGuid(), "default.prtdot", false,
            TemplateFile: @"C:\Templates\default.prtdot", TemplateState: new(new(1, 2, 4), 24, digest),
            TemplateQualification: digest);
        Assert.Equal("part", scope.DocumentKind);
        Assert.Equal(CreatedPartWriteScope.QualifiedPartCapability, scope.RequiredCapability);
        Assert.Equal(template, CreatedPartWritePlan.Read(template.ToJson()));
        Assert.Throws<ArgumentException>(() => CreatedPartWritePlan.Read((template with { TemplateQualification = null }).ToJson()));
        Assert.Throws<ArgumentException>(() => CreatedPartWriteScope.Parse((scope with { Kind = "assembly" }).ToPayload()));

        var previous = scope with { PriorChangeId = "c_01M7Y8AA3Y6ASY1TV5N3MY9Y68", PriorLease = Guid.NewGuid() };
        var close = new CreatedPartWritePlan(previous, Guid.NewGuid(), "Part1", false, digest, 42);
        Assert.Equal(close, CreatedPartWritePlan.Read(close.ToJson()));
        Assert.Throws<ArgumentException>(() => CreatedPartWritePlan.Read((close with { Dirty = true }).ToJson()));
        Assert.DoesNotContain("qualifiedPart", (scope with { QualifiedPart = false }).ToPayload().GetRawText());
    }

    [Fact]
    public void Qualified_drawing_binds_the_exact_measured_paper_and_sheet()
    {
        var scope = new CreatedPartWriteScope(new(42, DateTimeOffset.UnixEpoch), Kind: "drawing", QualifiedDrawing: true);
        var digest = new string('A', 64);
        var paper = new CreatedDrawingPaper("Sheet1", 2, .4318, .2794);
        var template = new CreatedPartWritePlan(scope, Guid.NewGuid(), "default.drwdot", false,
            TemplateFile: @"C:\Templates\default.drwdot", TemplateState: new(new(1, 2, 4), 24, digest),
            TemplateQualification: digest, DrawingPaper: paper);
        Assert.Equal(CreatedPartWriteScope.QualifiedDrawingCapability, scope.RequiredCapability);
        Assert.Equal(template, CreatedPartWritePlan.Read(template.ToJson()));
        Assert.NotEqual(template.ComputeHash(), (template with { DrawingPaper = paper with { Size = 0 } }).ComputeHash());
        Assert.Throws<ArgumentException>(() => CreatedPartWritePlan.Read((template with { DrawingPaper = null }).ToJson()));
        Assert.Throws<ArgumentException>(() => CreatedPartWritePlan.Read((template with { DrawingPaper = paper with { Width = 0 } }).ToJson()));
        Assert.Throws<ArgumentException>(() => CreatedPartWriteScope.Parse((scope with { Kind = "assembly" }).ToPayload()));
    }

    private static JsonElement Snippet(string code, string newDocument, string[] targets) =>
        JsonSerializer.SerializeToElement(new { code, purpose = "Create a part", effects = "edits-open-document", newDocument, targets });

    private static DocumentWriteInspection Inspect(JsonElement payload) =>
        DocumentWriteInspection.Bind(payload, CallerInfo.Windows, null);
}
