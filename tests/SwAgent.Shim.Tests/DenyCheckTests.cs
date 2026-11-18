using System.Text;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The PreToolUse deny check (SPEC/01 §10, §14 item 11).</summary>
public sealed class DenyCheckTests
{
    private static (int Exit, string Output, string Log) Run(string input)
    {
        using var output = new MemoryStream();
        using var log = new StringWriter();
        var exit = DenyCheck.Run(new MemoryStream(Encoding.UTF8.GetBytes(input)), output, log);
        return (exit, Encoding.UTF8.GetString(output.ToArray()), log.ToString());
    }

    [Theory]
    [InlineData("C:\\work\\part.sldprt")]
    [InlineData("C:\\work\\PART.SLDPRT")]
    [InlineData("/mnt/c/work/asm.SldAsm")]
    [InlineData("drawing.slddrw")]
    [InlineData("part.sldprt.")]
    [InlineData("part.sldprt . ")]
    [InlineData("part.sldprt::$DATA")]
    [InlineData("part.SLDPRT::$data.")]
    public void SolidWorks_files_are_recognised(string path) => Assert.True(DenyCheck.IsSolidWorksFile(path));

    [Theory]
    [InlineData("part.sldprt.bak")]
    [InlineData("part.sldprtx")]
    [InlineData("C:\\work\\notes.md")]
    [InlineData("sldprt")]
    [InlineData("")]
    [InlineData("a.sldlfp")]
    public void Other_files_are_not(string path) => Assert.False(DenyCheck.IsSolidWorksFile(path));

    [Theory]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":"/mnt/c/w/part.sldprt"}}""")]
    [InlineData("""{"tool_name":"Edit","tool_input":{"file_path":"C:\\w\\PART.SLDPRT","old_string":"a"}}""")]
    [InlineData("""{"tool_name":"Write","tool_input":{"path":"x.slddrw","content":""}}""")]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":"a.txt","path":"b.SLDASM"}}""")]
    public void A_solidworks_path_is_denied(string input)
    {
        var (exit, output, _) = Run(input);
        Assert.Equal(0, exit);
        Assert.Equal(DenyCheck.DenyJson + "\n", output);
    }

    [Theory]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":"/home/u/notes.md"}}""")]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":42}}""")]
    [InlineData("""{"tool_name":"Read"}""")]
    [InlineData("""{"tool_name":"Read","tool_input":"part.sldprt"}""")]
    [InlineData("[]")]
    public void Anything_else_is_allowed_silently(string input)
    {
        var (exit, output, _) = Run(input);
        Assert.Equal(0, exit);
        Assert.Equal("", output);
    }

    [Fact]
    public void Unreadable_input_is_a_non_blocking_error()
    {
        var (exit, output, log) = Run("not json");
        Assert.Equal(1, exit);
        Assert.Equal("", output);
        Assert.Contains("not JSON", log, StringComparison.Ordinal);
    }

    [Fact]
    public void The_deny_answer_is_the_hook_shape_claude_code_reads()
    {
        using var document = System.Text.Json.JsonDocument.Parse(DenyCheck.DenyJson);
        var output = document.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", output.GetProperty("hookEventName").GetString());
        Assert.Equal("deny", output.GetProperty("permissionDecision").GetString());
        Assert.Equal("SolidWorks files are binary; use the sw_* tools", output.GetProperty("permissionDecisionReason").GetString());
    }
}
