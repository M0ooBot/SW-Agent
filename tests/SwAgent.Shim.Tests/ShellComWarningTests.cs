using System.Text.Json;
using Xunit;

namespace SwAgent.Shim.Tests;

public sealed class ShellComWarningTests
{
    [Theory]
    [InlineData("Bash", "python -c 'import win32com.client'", true)]
    [InlineData("PowerShell", "New-Object -ComObject SldWorks.Application.34", true)]
    [InlineData("Bash", "powershell -Command GetActiveObject", true)]
    [InlineData("Bash", "cscript.exe //nologo scripts/solidworks-probe.vbs", true)]
    [InlineData("Bash", "cscript.exe //nologo scripts/other.vbs", false)]
    [InlineData("Bash", "git -C SW-Macro-Database status --short", false)]
    [InlineData("PowerShell", "Get-ChildItem docs", false)]
    [InlineData("Bash", "python -m pytest tests", false)]
    public void Both_shell_hooks_advise_once_without_a_permission_decision(string tool, string command, bool warn)
    {
        Check(codex: true);
        Check(codex: false);

        void Check(bool codex)
        {
            // Codex sends the canonical Bash hook name for its shell on either platform.
            var hookTool = codex ? "Bash" : tool;
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { tool_name = hookTool, tool_input = new { command } });
            List<string> events = [];
            using var input = new MemoryStream(payload);
            using var output = new StringWriter();
            var status = codex ? CodexDenyCheck.Run(input, output, TextWriter.Null, events.Add) :
                ShellComWarning.Run(input, output, events.Add);
            Assert.Equal(0, status);
            if (!warn)
            {
                Assert.Empty(output.ToString());
                Assert.Empty(events);
                return;
            }
            Assert.Equal(hookTool, Assert.Single(events));
            using var advisory = JsonDocument.Parse(output.ToString());
            var specific = advisory.RootElement.GetProperty("hookSpecificOutput");
            Assert.Equal("PreToolUse", specific.GetProperty("hookEventName").GetString());
            Assert.Contains("direct SolidWorks COM", specific.GetProperty("additionalContext").GetString(), StringComparison.Ordinal);
            Assert.False(specific.TryGetProperty("permissionDecision", out _));
        }
    }

    [Fact]
    public void The_installed_shim_records_metadata_without_command_text()
    {
        var directory = Directory.CreateTempSubdirectory("swagent-hook-flags-");
        try
        {
            var bin = directory.CreateSubdirectory("bin");
            ShellComWarning.Record("codex", "Bash", bin.FullName);
            var flags = Path.Combine(directory.FullName, "logs", "direct-com");
            var file = Assert.Single(Directory.EnumerateFiles(flags, "*.json"));
            using var record = JsonDocument.Parse(File.ReadAllBytes(file));
            Assert.Equal("direct_com", record.RootElement.GetProperty("flag").GetString());
            Assert.Equal("codex", record.RootElement.GetProperty("client").GetString());
            Assert.Equal("Bash", record.RootElement.GetProperty("tool").GetString());
            Assert.Equal(4, record.RootElement.EnumerateObject().Count());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Malformed_advisory_input_stays_silent_and_non_blocking()
    {
        using var input = new MemoryStream("invalid"u8.ToArray());
        using var output = new StringWriter();
        Assert.Equal(0, ShellComWarning.Run(input, output));
        Assert.Empty(output.ToString());
    }
}
