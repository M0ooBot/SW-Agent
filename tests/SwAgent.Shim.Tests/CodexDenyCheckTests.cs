using System.Text.Json;
using Xunit;

namespace SwAgent.Shim.Tests;

public class CodexDenyCheckTests
{
    [Theory]
    [InlineData("Bash", "Get-Content -LiteralPath 'C:\\CAD\\assembly.SLDASM'", true)]
    [InlineData("Bash", "cat '/mnt/c/Working Drawings/test.slddrw'", true)]
    [InlineData("apply_patch", "*** Begin Patch\n*** Delete File: part.sldprt\n*** End Patch", true)]
    [InlineData("apply_patch", "*** Begin Patch\n*** Update File: text.txt\n*** Move to: part.sldprt\n*** End Patch", true)]
    [InlineData("Bash", "git status --short", false)]
    [InlineData("Bash", "cat test.sldasmapping.txt", false)]
    [InlineData("apply_patch", "*** Begin Patch\n*** Add File: README.md\n+sample.sldprt\n*** End Patch", false)]
    public void Checks_Codex_commands(string tool, string command, bool denied)
    {
        Verify(Input(tool, command), denied ? (tool == "Bash" ? CodexDenyCheck.ShellDenyJson : DenyCheck.DenyJson) : string.Empty);
    }

    [Theory]
    [InlineData("Test-Path 'C:\\CAD\\Gear Box.SLDASM'")]
    [InlineData("Get-Item C:\\CAD\\gear.sldprt | Select-Object Length, LastWriteTime")]
    [InlineData("Get-ChildItem -Recurse -Filter *.sldprt | Select-Object FullName")]
    [InlineData("ls -la /mnt/c/CAD/*.SLDPRT")]
    [InlineData("test -f /mnt/c/CAD/gear.sldprt && echo found")]
    [InlineData("find /mnt/c/CAD -iname '*.sldasm' 2>/dev/null")]
    [InlineData("stat -c %s gear.sldprt")]
    public void Metadata_only_commands_may_name_SolidWorks_files(string command)
    {
        Verify(Input("Bash", command), string.Empty);
    }

    [Theory]
    [InlineData("ls gear.sldprt; cat gear.sldprt")]
    [InlineData("ls gear.sldprt && Get-Content gear.sldprt")]
    [InlineData("find . -name '*.sldprt' -delete")]
    [InlineData("find . -name '*.sldprt' -exec cp {} /tmp ;")]
    [InlineData("ls > gear.sldprt")]
    [InlineData("Test-Path (Get-Content list.txt) gear.sldprt")]
    [InlineData("python -c \"import os; print(os.path.exists('gear.sldasm'))\"")]
    [InlineData("Copy-Item a.sldprt b.sldprt")]
    [InlineData("ls 'unterminated gear.sldprt")]
    public void Commands_that_may_open_or_change_a_SolidWorks_file_are_denied(string command)
    {
        Verify(Input("Bash", command), CodexDenyCheck.ShellDenyJson);
    }

    [Fact]
    public void The_shell_denial_names_the_allowed_alternatives()
    {
        using var document = JsonDocument.Parse(CodexDenyCheck.ShellDenyJson);
        var output = document.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("deny", output.GetProperty("permissionDecision").GetString());
        var reason = output.GetProperty("permissionDecisionReason").GetString()!;
        Assert.Contains("Test-Path", reason, StringComparison.Ordinal);
        Assert.Contains("sw_references", reason, StringComparison.Ordinal);
        Assert.Contains("Exists", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Unreadable_hook_payload_is_denied()
    {
        Verify("invalid"u8.ToArray(), DenyCheck.DenyJson);
    }

    private static byte[] Input(string tool, string command) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        tool_name = tool,
        tool_input = new { command },
    });

    private static void Verify(byte[] input, string expected)
    {
        using var stream = new MemoryStream(input);
        using var output = new StringWriter();
        using var log = new StringWriter();
        Assert.Equal(DenyCheck.ExitDecided, CodexDenyCheck.Run(stream, output, log, new ShellHookContext("codex")));
        Assert.Equal(expected, output.ToString().TrimEnd());
    }
}
