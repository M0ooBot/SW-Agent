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
        Verify(Input(tool, command), denied ? (tool == "Bash" ? CodexDenyCheck.ShellDenyJson : CodexDenyCheck.PatchDenyJson) : string.Empty);
    }

    private const string WslRoot = @"\\wsl.localhost\Ubuntu\";

    [Theory]
    [InlineData("Test-Path 'C:\\CAD\\Gear Box.SLDASM'", false)]
    [InlineData("Get-Item C:\\CAD\\gear.sldprt | Select-Object Length, LastWriteTime", false)]
    [InlineData("Get-ChildItem -Recurse -Filter *.sldprt | Select-Object FullName", false)]
    [InlineData("ls -la /mnt/c/CAD/*.SLDPRT", false)]
    [InlineData("test -f /mnt/c/CAD/gear.sldprt && echo found", true)]
    [InlineData("find /mnt/c/CAD -iname '*.sldasm' 2>/dev/null", true)]
    [InlineData("stat -c %s gear.sldprt", true)]
    [InlineData("Get-Item gear.sldprt 2> $null", false)]
    public void Metadata_only_commands_may_name_SolidWorks_files(string command, bool wsl)
    {
        Verify(Input("Bash", command), string.Empty, wsl ? WslRoot : null);
    }

    [Theory]
    [InlineData("find /v \"\" gear.sldprt", null)]
    [InlineData("find . -iname '*.sldasm'", null)]
    [InlineData("Write-Output ${c:gear.sldprt}", null)]
    [InlineData("echo ${C:\\CAD\\gear.sldprt}", null)]
    [InlineData("env -S'cat gear.sldprt' ls", WslRoot)]
    [InlineData("tree -o gear.sldprt .", WslRoot)]
    [InlineData("git -c core.fsmonitor='cat gear.sldprt' status", WslRoot)]
    [InlineData("$x = @'\n'@\nGet-Content gear.sldprt", null)]
    [InlineData("echo \"${c:gear.sldprt}\"", null)]
    [InlineData("env -u ls cat gear.sldprt", WslRoot)]
    [InlineData("exec -a ls cat gear.sldprt", WslRoot)]
    [InlineData("GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=core.fsmonitor GIT_CONFIG_VALUE_0='cat gear.sldprt' git status", WslRoot)]
    [InlineData("[[ -v 'x[$(cat gear.sldprt)]' ]]", WslRoot)]
    [InlineData("find.exe /v \"\" gear.sldprt", WslRoot)]
    [InlineData("LS gear.sldprt", WslRoot)]
    [InlineData("sl gear.sldprt", WslRoot)]
    [InlineData("ls gear.sldprt > nul", WslRoot)]
    [InlineData("stat gear.sldprt", null)]
    [InlineData("test -f gear.sldprt", null)]
    public void Commands_that_only_look_like_metadata_are_denied(string command, string? wslRoot)
    {
        // Without a WSL root the command may be PowerShell (find is find.exe there, ${c:…} reads the file).
        Verify(Input("Bash", command), CodexDenyCheck.ShellDenyJson, wslRoot);
    }

    [Fact]
    public void A_command_the_reader_struggles_with_still_gets_an_answer()
    {
        Verify(Input("Bash", "$x = @'\n'@\nWrite-Output hi"), string.Empty);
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
        Verify("invalid"u8.ToArray(), CodexDenyCheck.UnreadableDenyJson);
    }

    private static byte[] Input(string tool, string command) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        tool_name = tool,
        tool_input = new { command },
    });

    private static void Verify(byte[] input, string expected, string? wslRoot = null)
    {
        using var stream = new MemoryStream(input);
        using var output = new StringWriter();
        using var log = new StringWriter();
        Assert.Equal(DenyCheck.ExitDecided, CodexDenyCheck.Run(stream, output, log, new ShellHookContext("codex", WslRoot: wslRoot)));
        Assert.Equal(expected, output.ToString().TrimEnd());
    }
}
