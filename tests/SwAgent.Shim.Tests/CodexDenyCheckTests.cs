using System.Text.Json;
using Xunit;

namespace SwAgent.Shim.Tests;

public class CodexDenyCheckTests
{
    [Theory]
    [InlineData("Bash", "Get-Content -LiteralPath 'C:\\CAD\\assembly.SLDASM'", true)]
    [InlineData("Bash", "cat '/mnt/c/Working Drawings/test.slddrw'", true)]
    [InlineData("Bash", "New-Object -ComObject SldWorks.Application.34", true)]
    [InlineData("apply_patch", "*** Begin Patch\n*** Delete File: part.sldprt\n*** End Patch", true)]
    [InlineData("apply_patch", "*** Begin Patch\n*** Update File: text.txt\n*** Move to: part.sldprt\n*** End Patch", true)]
    [InlineData("Bash", "git status --short", false)]
    [InlineData("Bash", "cat test.sldasmapping.txt", false)]
    [InlineData("apply_patch", "*** Begin Patch\n*** Add File: README.md\n+sample.sldprt\n*** End Patch", false)]
    public void Checks_Codex_commands(string tool, string command, bool denied)
    {
        var input = JsonSerializer.SerializeToUtf8Bytes(new
        {
            tool_name = tool,
            tool_input = new { command },
        });

        Verify(input, denied);
    }

    [Fact]
    public void Unreadable_hook_payload_is_denied()
    {
        Verify("invalid"u8.ToArray(), true);
    }

    private static void Verify(byte[] input, bool denied)
    {
        using var stream = new MemoryStream(input);
        using var output = new StringWriter();
        using var log = new StringWriter();
        Assert.Equal(DenyCheck.ExitDecided, CodexDenyCheck.Run(stream, output, log));
        Assert.Equal(denied ? DenyCheck.DenyJson : string.Empty, output.ToString().TrimEnd());
    }
}
