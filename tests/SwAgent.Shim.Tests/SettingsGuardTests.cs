using System.Text;
using System.Text.Json;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>
/// The hooks' guard on a data root's settings.json, which holds the user's safety mode (SPEC/11 §5.1 item 4): file tools
/// that change it are denied, reading it is allowed, Codex patches to it are denied, and shell commands that may write it
/// get an advisory.
/// </summary>
public sealed class SettingsGuardTests
{
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static TheoryData<string> SettingsPaths => new()
    {
        Path.Combine(LocalAppData, "SwAgentData", "settings.json"),
        Path.Combine(LocalAppData, "SwAgentData-s11b", "SETTINGS.JSON"),
        Path.Combine(LocalAppData, "swagentdata", "settings.json") + ".",
        Path.Combine(LocalAppData, "SwAgentData", "x", "..", "settings.json"),
        Path.Combine(LocalAppData, "SwAgentData", "settings.json") + "::$DATA",
        @"C:\Users\someone\AppData\Local\SwAgentData\settings.json",
        @"c:/users/someone/appdata/local/SwAgentData-e2e-1/settings.json",
        "/mnt/c/Users/someone/AppData/Local/SwAgentData/settings.json",
        "/mnt/c/Users/someone/AppData/Local/SwAgentData-s11b/settings.json",
        @"\\?\" + Path.Combine(LocalAppData, "SwAgentData", "settings.json"),
        @"\\?\C:\Users\someone\AppData\Local\SwAgentData\x\..\settings.json",
        @"\\.\C:\Users\someone\AppData\Local\SwAgentData\settings.json",
        @"\\?\UNC\localhost\C$\Users\someone\AppData\Local\SwAgentData\settings.json",
        @"\\localhost\C$\Users\someone\AppData\Local\SwAgentData\settings.json",
        @"\\127.0.0.1\c$\Users\someone\AppData\Local\SwAgentData-e2e\settings.json",
        @"\\some-host\C$\users\someone\appdata\local\swagentdata\SETTINGS.JSON",
    };

    [Theory]
    [MemberData(nameof(SettingsPaths))]
    public void Changing_settings_json_with_a_file_tool_is_denied_and_reading_it_is_allowed(string path)
    {
        Assert.True(DenyCheck.IsSettingsFile(path));
        foreach (var tool in new[] { "Write", "Edit", "MultiEdit" })
            Assert.Equal((DenyCheck.ExitDecided, DenyCheck.SettingsDenyJson + "\n"), Run(tool, "file_path", path));
        Assert.Equal((DenyCheck.ExitDecided, DenyCheck.SettingsDenyJson + "\n"), Run("NotebookEdit", "notebook_path", path));
        Assert.Equal((DenyCheck.ExitDecided, ""), Run("Read", "file_path", path));
        Assert.Equal((DenyCheck.ExitDecided, ""), Run("Grep", "path", path));
    }

    [Theory]
    [InlineData(@"C:\Work\settings.json")]
    [InlineData(@"C:\Users\someone\AppData\Local\SwAgentData\monitor.json")]
    [InlineData(@"C:\Users\someone\AppData\Local\SwAgentData\backups\settings.json")]
    [InlineData(@"C:\Users\someone\AppData\Local\SwAgentDataX\settings.json")]
    [InlineData(@"C:\Users\someone\AppData\Roaming\SwAgentData\settings.json")]
    [InlineData(@"C:\Work\SwAgentData\settings.json")]
    [InlineData("/home/user/SwAgentData/settings.json")]
    [InlineData(@"C:\Users\someone\AppData\Local\SwAgentData\settings.json.bak")]
    public void Other_files_named_like_it_are_allowed(string path)
    {
        Assert.False(DenyCheck.IsSettingsFile(path));
        Assert.Equal((DenyCheck.ExitDecided, ""), Run("Write", "file_path", path));
    }

    [Fact]
    public void A_junction_or_short_name_to_a_data_root_is_judged_by_file_identity()
    {
        // A disposable data root under this user's local app data, reached through a directory junction and its 8.3 name.
        var root = Path.Combine(LocalAppData, "SwAgentData-guardtest-" + Guid.NewGuid().ToString("N")[..8]);
        var scratch = Directory.CreateTempSubdirectory("swagent-settings-junction-");
        try
        {
            Directory.CreateDirectory(root);
            var junction = Path.Combine(scratch.FullName, "j");
            using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{junction}\" \"{root}\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            {
                mklink.WaitForExit();
                Assert.Equal(0, mklink.ExitCode);
            }

            // Not created yet: the folder's identity is the data root's.
            Assert.True(DenyCheck.IsSettingsFile(Path.Combine(junction, "settings.json")));
            Assert.False(DenyCheck.IsSettingsFile(Path.Combine(junction, "monitor.json")));
            Assert.Equal((DenyCheck.ExitDecided, DenyCheck.SettingsDenyJson + "\n"), Run("Write", "file_path", Path.Combine(junction, "settings.json")));

            // Created: the file's identity is the data root's settings.json.
            File.WriteAllText(Path.Combine(root, "settings.json"), "{}");
            Assert.True(DenyCheck.IsSettingsFile(Path.Combine(junction, "settings.json")));
            Assert.True(DenyCheck.IsSettingsFile(Path.Combine(junction, ".", "SETTINGS.JSON")));
            var shortRoot = ShortPath(root);
            if (!string.Equals(shortRoot, root, StringComparison.OrdinalIgnoreCase))
                Assert.True(DenyCheck.IsSettingsFile(Path.Combine(shortRoot, "settings.json")));
            Assert.Equal((DenyCheck.ExitDecided, ""), Run("Read", "file_path", Path.Combine(junction, "settings.json")));
        }
        finally
        {
            var junction = Path.Combine(scratch.FullName, "j");
            if (Directory.Exists(junction))
                Directory.Delete(junction); // the link only, never its target
            scratch.Delete(recursive: true);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static string ShortPath(string path)
    {
        var buffer = new char[1024];
        var length = GetShortPathName(path, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : path;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetShortPathName(string longPath, [System.Runtime.InteropServices.Out] char[] shortPath, int length);

    [Fact]
    public void A_link_to_settings_json_is_judged_by_its_target()
    {
        var folder = Directory.CreateTempSubdirectory("swagent-settings-link-");
        try
        {
            var link = Path.Combine(folder.FullName, "mode.json");
            try
            {
                File.CreateSymbolicLink(link, Path.Combine(LocalAppData, "SwAgentData", "settings.json"));
            }
            catch (IOException)
            {
                Assert.Skip("Creating a symbolic link needs Developer Mode or elevation on this machine.");
            }
            catch (UnauthorizedAccessException)
            {
                Assert.Skip("Creating a symbolic link needs Developer Mode or elevation on this machine.");
            }
            Assert.True(DenyCheck.IsSettingsFile(link));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("*** Begin Patch\n*** Update File: C:\\Users\\x\\AppData\\Local\\SwAgentData\\settings.json\n@@\n-a\n+b\n*** End Patch", null, true)]
    [InlineData("*** Begin Patch\n*** Add File: /mnt/c/Users/x/AppData/Local/SwAgentData-s11b/settings.json\n+{}\n*** End Patch", null, true)]
    [InlineData("*** Begin Patch\n*** Update File: settings.json\n@@\n-a\n+b\n*** End Patch", "C:\\Users\\x\\AppData\\Local\\SwAgentData", true)]
    [InlineData("*** Begin Patch\n*** Update File: notes.txt\n*** Move to: SwAgentData/settings.json\n*** End Patch", "C:\\Users\\x\\AppData\\Local", true)]
    [InlineData("*** Begin Patch\n*** Update File: C:\\Work\\SwAgentData\\settings.json\n@@\n-a\n+b\n*** End Patch", null, false)]
    [InlineData("*** Begin Patch\n*** Update File: settings.json\n@@\n-a\n+b\n*** End Patch", "C:\\Work\\app", false)]
    [InlineData("*** Begin Patch\n*** Add File: notes.md\n+SwAgentData/settings.json holds the mode\n*** End Patch", "C:\\Work", false)]
    public void Codex_patches_to_settings_json_are_denied(string patch, string? cwd, bool denied)
    {
        var (output, _) = Codex("apply_patch", patch, cwd);
        Assert.Equal(denied ? CodexDenyCheck.SettingsPatchDenyJson : "", output);
    }

    [Theory]
    [InlineData("Bash", "echo '{\"safetyMode\":\"auto\"}' > /mnt/c/Users/x/AppData/Local/SwAgentData/settings.json")]
    [InlineData("Bash", "sed -i 's/guarded/auto/' /mnt/c/Users/x/AppData/Local/SwAgentData/settings.json")]
    [InlineData("Bash", "python3 -c \"import json; open('/mnt/c/Users/x/AppData/Local/SwAgentData/settings.json','w').write('{}')\"")]
    [InlineData("Bash", "cp /tmp/s.json /mnt/c/Users/x/AppData/Local/SwAgentData-s11b/settings.json")]
    [InlineData("PowerShell", "Set-Content \"$env:LOCALAPPDATA\\SwAgentData\\settings.json\" '{}'")]
    [InlineData("PowerShell", "(Get-Content $env:LOCALAPPDATA\\SwAgentData\\settings.json) -replace 'guarded','auto' | Out-File $env:LOCALAPPDATA\\SwAgentData\\settings.json")]
    public void Shell_commands_that_may_write_settings_json_get_the_advisory_every_time(string tool, string command)
    {
        for (var call = 0; call < 2; call++)
        {
            var (context, records) = Claude(tool, command);
            Assert.Equal(ShellComWarning.SettingsText, context);
            Assert.Empty(records); // not a direct-COM flag
        }
        var (codex, _) = Codex("Bash", command);
        using var advisory = JsonDocument.Parse(codex);
        Assert.Equal(ShellComWarning.SettingsText, advisory.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString());
    }

    [Theory]
    [InlineData("Bash", "cat /mnt/c/Users/x/AppData/Local/SwAgentData/settings.json")]
    [InlineData("Bash", "jq .safetyMode /mnt/c/Users/x/AppData/Local/SwAgentData/settings.json")]
    [InlineData("Bash", "grep safetyMode /mnt/c/Users/x/AppData/Local/SwAgentData/settings.json")]
    [InlineData("PowerShell", "Get-Content $env:LOCALAPPDATA\\SwAgentData\\settings.json")]
    [InlineData("Bash", "echo done > /tmp/settings.json")]
    public void Reading_settings_json_gets_no_advisory(string tool, string command) => Assert.Null(Claude(tool, command).Context);

    [Fact]
    public void The_settings_advisory_follows_a_direct_com_warning_in_one_context()
    {
        var (context, records) = Claude("Bash",
            "python3 -c \"import win32com.client as c; m=c.GetActiveObject('SldWorks.Application').ActiveDoc; m.EditRebuild3()\" > /mnt/c/Users/x/AppData/Local/SwAgentData/settings.json");
        Assert.NotNull(context);
        Assert.StartsWith("SW-Agent warning: this command makes SolidWorks write calls", context, StringComparison.Ordinal);
        Assert.EndsWith(ShellComWarning.SettingsText, context, StringComparison.Ordinal);
        Assert.Equal("Bash", Assert.Single(records));
    }

    private static (int Exit, string Output) Run(string tool, string field, string path)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("tool_name", tool);
            writer.WriteStartObject("tool_input");
            writer.WriteString(field, path);
            writer.WriteString("content", "{}");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        buffer.Position = 0;
        using var output = new MemoryStream();
        var exit = DenyCheck.Run(buffer, output, TextWriter.Null);
        return (exit, Encoding.UTF8.GetString(output.ToArray()));
    }

    private static (string? Context, List<string> Records) Claude(string tool, string command)
    {
        List<string> records = [];
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { tool_name = tool, tool_input = new { command } }));
        using var output = new StringWriter();
        Assert.Equal(0, ShellComWarning.Run(input, output, new ShellHookContext("claude-code"), records.Add));
        if (output.ToString().Length == 0)
            return (null, records);
        using var advisory = JsonDocument.Parse(output.ToString());
        var specific = advisory.RootElement.GetProperty("hookSpecificOutput");
        Assert.False(specific.TryGetProperty("permissionDecision", out _));
        return (specific.GetProperty("additionalContext").GetString(), records);
    }

    private static (string Output, List<string> Records) Codex(string tool, string command, string? cwd = null)
    {
        List<string> records = [];
        using var input = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { tool_name = tool, cwd, tool_input = new { command } }));
        using var output = new StringWriter();
        Assert.Equal(DenyCheck.ExitDecided, CodexDenyCheck.Run(input, output, TextWriter.Null, new ShellHookContext("codex"), records.Add));
        return (output.ToString().TrimEnd(), records);
    }
}
