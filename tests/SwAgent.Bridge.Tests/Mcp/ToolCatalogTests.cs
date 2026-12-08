using System.Text.Json;
using SwAgent.Bridge.Mcp;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

/// <summary>
/// The bridge serves src/Shared/mcp-tools.json as it is (SPEC/01 §11). The process-level comparison
/// of <c>--dump-tools</c> with the file is <see cref="Tools.SharedToolListTests"/>.
/// </summary>
public sealed class ToolCatalogTests
{
    private static string SharedToolListPath => Path.Combine(TestPaths.RepoRoot, "src", "Shared", "mcp-tools.json");

    [Fact]
    public void The_advertised_state_token_limit_matches_the_worker()
    {
        var tool = ToolCatalog.Shared().Find("sw_run_snippet")!;
        var parameter = tool.InputSchema.GetProperty("properties").GetProperty("expectedState");
        Assert.Equal(SwAgent.Core.Ipc.AgentWriteRequest.MaxStateTokenLength, parameter.GetProperty("maxLength").GetInt32());
    }

    [Fact]
    public void The_served_list_is_the_embedded_shared_file()
    {
        using var shared = JsonDocument.Parse(File.ReadAllBytes(SharedToolListPath));
        using var served = JsonDocument.Parse(ToolCatalog.Shared().ToJson());
        Assert.True(JsonElement.DeepEquals(shared.RootElement, served.RootElement));
    }

    [Fact]
    public void Every_definition_is_one_the_argument_checker_supports_and_fits_the_description_limit()
    {
        var catalog = ToolCatalog.Shared(); // CheckSchema runs for each tool
        foreach (var tool in catalog.List.Tools)
        {
            Assert.True(tool.Description!.Length < 2048, tool.Name);
            if (tool.Name is "sw_run_script" or "sw_run_snippet" or "sw_undo_change" or "sw_cleanup_change")
            {
                Assert.False(tool.Annotations?.ReadOnlyHint, tool.Name);
                Assert.True(tool.Annotations?.DestructiveHint, tool.Name);
            }
            else if (tool.Name == "sw_checkpoint_document")
            {
                Assert.False(tool.Annotations?.ReadOnlyHint, tool.Name);
                Assert.False(tool.Annotations?.DestructiveHint, tool.Name);
            }
            else
                Assert.True(tool.Annotations?.ReadOnlyHint, tool.Name);
        }
        Assert.True(ToolCatalog.Instructions.Length < 2048);
    }

    [Fact]
    public void Startup_guidance_points_to_enabled_extensions_first()
    {
        var startup = ToolCatalog.Instructions.Split('\n', 2)[0];
        var status = ToolCatalog.Shared().Find("sw_status")!.Description!;
        foreach (var guidance in new[] { startup, status })
        {
            Assert.Contains("extension_tools() if available", guidance, StringComparison.Ordinal);
            Assert.Contains("extension_open(name)", guidance, StringComparison.Ordinal);
        }
        Assert.Contains("extension_tools(name)", startup, StringComparison.Ordinal);
        Assert.Contains("extension_call(name, tool, args)", startup, StringComparison.Ordinal);
    }

    [Fact]
    public void Test_sleep_is_listed_only_when_asked()
    {
        Assert.Null(ToolCatalog.Shared().Find(ToolCatalog.TestSleepTool));
        Assert.Null(ToolCatalog.ForBridge(includeTestSleep: false).Find(ToolCatalog.TestSleepTool));
        var withSleep = ToolCatalog.ForBridge(includeTestSleep: true);
        Assert.NotNull(withSleep.Find(ToolCatalog.TestSleepTool));
        Assert.Equal(ToolCatalog.Shared().List.Tools.Count + 1, withSleep.List.Tools.Count);
    }

    [Fact]
    public void Test_job_and_the_slot_argument_are_served_only_when_asked_and_never_dumped()
    {
        var shared = ToolCatalog.Shared();
        Assert.Null(shared.Find(ToolCatalog.TestJobTool));
        Assert.DoesNotContain("\"slot\"", shared.Find("sw_query")!.InputSchema.GetRawText(), StringComparison.Ordinal);

        var debug = ToolCatalog.ForBridge(includeTestSleep: false, includeTestJob: true, includeSlotArgument: true);
        Assert.NotNull(debug.Find(ToolCatalog.TestJobTool));
        Assert.Contains("\"slot\"", debug.Find("sw_query")!.InputSchema.GetRawText(), StringComparison.Ordinal);

        var args = ToolArguments.Bind(debug.Find(ToolCatalog.TestJobTool)!, new Dictionary<string, JsonElement>
        {
            ["what"] = JsonDocument.Parse("\"setPreference\"").RootElement,
            ["args"] = JsonDocument.Parse("""{"kind":"toggle","id":7,"value":true}""").RootElement,
        });
        Assert.Equal("""{"what":"setPreference","args":{"kind":"toggle","id":7,"value":true}}""", args.ToPayload("timeoutSeconds").GetRawText());
        Assert.Equal(30, args.Int("timeoutSeconds", 0));
        using var fixture = JsonDocument.Parse("""{"action":"openBystander","pid":42,"started":"2026-11-23T17:00:00Z","path":"C:\\scratch\\part.sldprt"}""");
        var acceptance = ToolArguments.Bind(debug.Find(ToolCatalog.TestJobTool)!, new Dictionary<string, JsonElement>
        {
            ["what"] = JsonSerializer.SerializeToElement("phaseEFixture"),
            ["args"] = fixture.RootElement,
        });
        Assert.Equal("phaseEFixture", acceptance.ToPayload("timeoutSeconds").GetProperty("what").GetString());
        using var baseline = JsonDocument.Parse("""{"pid":42,"started":"2026-11-23T17:00:00Z","path":"C:\\scratch\\assembly.sldasm"}""");
        var probe = ToolArguments.Bind(debug.Find(ToolCatalog.TestJobTool)!, new Dictionary<string, JsonElement>
        {
            ["what"] = JsonSerializer.SerializeToElement("assemblyReadBaseline"),
            ["args"] = baseline.RootElement,
        }).ToPayload("timeoutSeconds");
        Assert.Equal("assemblyReadBaseline", probe.GetProperty("what").GetString());
        Assert.True(JsonElement.DeepEquals(baseline.RootElement, probe.GetProperty("args")));
        Assert.Throws<ToolArgumentException>(() => ToolArguments.Bind(debug.Find(ToolCatalog.TestJobTool)!, new Dictionary<string, JsonElement>
        {
            ["what"] = JsonDocument.Parse("\"messageBox\"").RootElement,
            ["args"] = JsonDocument.Parse("[1]").RootElement,
        }));
    }
}
