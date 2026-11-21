using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class DocumentWriteInspectionTests
{
    private static readonly string[] SuppliedTargets = [@"C:\models\open.sldprt", "DOC:Part1"];
    private static readonly string[] NormalizedTargets = [@"C:\models\open.sldprt", "doc:Part1"];

    [Fact]
    public void Inspection_transmits_only_targets_and_operation_metadata()
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            code = "return model.Save3();",
            purpose = "Try a document edit",
            effects = "edits-open-document",
            targets = SuppliedTargets,
            @params = new { size = 20 },
        });

        var inspection = DocumentWriteInspection.Bind(payload, CallerInfo.Windows, null);
        var transmitted = inspection.ToPayload();

        Assert.Equal(["effect", "targets"], transmitted.EnumerateObject().Select(property => property.Name));
        Assert.Equal(NormalizedTargets, DocumentWriteInspection.Parse(transmitted).Targets);
    }

    [Theory]
    [InlineData("edits-open-document", "part", true)]
    [InlineData("edits-open-document", "drawing", true)]
    [InlineData("writes-new-files", "part", false)]
    [InlineData("edits-open-document", "unknown", false)]
    public void Creation_requires_the_live_edit_effect_and_a_supported_type(string effect, string newDocument, bool valid)
    {
        var payload = JsonSerializer.SerializeToElement(new { code = "return null;", purpose = "Create", effects = effect, newDocument });

        if (valid)
            Assert.Equal(newDocument, DocumentWriteInspection.Parse(DocumentWriteInspection.Bind(payload, CallerInfo.Windows, null).ToPayload()).NewDocument);
        else
            Assert.Throws<ArgumentException>(() => DocumentWriteInspection.Bind(payload, CallerInfo.Windows, null));
    }
}
