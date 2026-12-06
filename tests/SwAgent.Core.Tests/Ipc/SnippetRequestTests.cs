using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed class SnippetRequestTests
{
    [Fact]
    public void Binds_primitives_and_explicit_targets()
    {
        using var data = JsonDocument.Parse("""
            {"code":"ctx.SetResult(null);","purpose":"Inspect the live part","effects":"read-only",
             "targets":["doc:Part1"],"params":{"precision":2,"scale":1.5,"details":true,"labels":["A","B"]},
             "activeConfiguration":"restore","outputFolder":null,"newDocument":null}
            """);
        var request = SnippetRequest.Parse(data.RootElement, CallerInfo.Windows);
        Assert.Equal("doc:Part1", Assert.Single(request.Targets));
        Assert.Equal(2, Assert.IsType<int>(request.Parameters["precision"]));
        Assert.Equal(1.5, Assert.IsType<double>(request.Parameters["scale"]));
        Assert.True(Assert.IsType<bool>(request.Parameters["details"]));
        Assert.Equal(["A", "B"], Assert.IsAssignableFrom<IReadOnlyList<string>>(request.Parameters["labels"]));
    }

    [Theory]
    [InlineData("purpose", "\"   \"")]
    [InlineData("targets", "[]")]
    [InlineData("effects", "\"modifies-models\"")]
    [InlineData("params", "{\"Targets\":[]}")]
    [InlineData("params", "{\"output\":null}")]
    [InlineData("params", "{\"count\":1,\"count\":2}")]
    [InlineData("params", "{\"scale\":1e1000}")]
    [InlineData("params", "{\"shape\":{}}")]
    [InlineData("newDocument", "{}")]
    [InlineData("outputFolder", "\"some-folder\"")]
    [InlineData("activeConfiguration", "\"leave\"")]
    [InlineData("verification", "\"Observed\"")]
    [InlineData("verification", "\"unverified\"")]
    [InlineData("verification", "true")]
    public void Refuses_workspace_changes_and_bad_parameters(string field, string replacement)
    {
        var json = new System.Text.Json.Nodes.JsonObject
        {
            ["code"] = "ctx.SetResult(42);",
            ["purpose"] = "Read a fixture",
            ["effects"] = "read-only",
            ["targets"] = new System.Text.Json.Nodes.JsonArray("doc:Part1"),
        };
        // Preserve duplicate properties and out-of-range numeric values in the inserted JSON.
        json.Remove(field);
        using var data = JsonDocument.Parse(json.ToJsonString().TrimEnd('}') + $",\"{field}\":{replacement}}}");
        Assert.Throws<ArgumentException>(() => SnippetRequest.Parse(data.RootElement, CallerInfo.Windows));
    }

    [Theory]
    [InlineData(null, ReadVerification.Verified)]
    [InlineData("verified", ReadVerification.Verified)]
    [InlineData("observed", ReadVerification.Observed)]
    [InlineData("auto", ReadVerification.Auto)]
    public void Binds_the_read_verification(string? verification, ReadVerification expected)
    {
        var json = new System.Text.Json.Nodes.JsonObject
        {
            ["code"] = "ctx.SetResult(42);", ["purpose"] = "Read a fixture", ["effects"] = "read-only",
            ["targets"] = new System.Text.Json.Nodes.JsonArray("doc:Asm1"),
        };
        if (verification is not null)
            json[ReadVerifications.Field] = verification;
        using var data = JsonDocument.Parse(json.ToJsonString());
        Assert.Equal(expected, SnippetRequest.Parse(data.RootElement, CallerInfo.Windows).Verification);
        Assert.Equal(expected, VerifiedScriptRequest.Parse(data.RootElement, CallerInfo.Windows).Verification);
        Assert.Equal(expected, ReadVerifications.Parse(expected.ToWire()));
    }
}
