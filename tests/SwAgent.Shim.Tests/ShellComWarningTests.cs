using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The shell hooks' direct-COM advisory: the write warning, the once-per-session reminder and its opt-out.</summary>
public sealed class ShellComWarningTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("swagent-shell-hook-");

    public void Dispose() => _scratch.Delete(recursive: true);

    private string Sessions => Path.Combine(_scratch.FullName, "hook-sessions");

    private string Project(string name = "project")
    {
        var project = Path.Combine(_scratch.FullName, name);
        Directory.CreateDirectory(project);
        return project;
    }

    private static string Script(string folder, string name, string content)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>Runs one hook call and returns its additionalContext (null when silent) and the metadata records.</summary>
    private (string? Context, List<string> Records) Hook(string tool, string command, string client = "claude-code",
        string? session = null, string? cwd = null, bool sessionState = true, string? wslRoot = null, string? safetyMode = null)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["session_id"] = session,
            ["cwd"] = cwd,
            ["hook_event_name"] = "PreToolUse",
            ["tool_name"] = tool,
            ["tool_input"] = new Dictionary<string, string> { ["command"] = command },
        });
        List<string> records = [];
        using var input = new MemoryStream(payload);
        using var output = new StringWriter();
        var context = new ShellHookContext(client, sessionState ? Sessions : null, wslRoot, safetyMode);
        var status = client == "codex"
            ? CodexDenyCheck.Run(input, output, TextWriter.Null, context, records.Add)
            : ShellComWarning.Run(input, output, context, records.Add);
        Assert.Equal(0, status);
        var text = output.ToString();
        if (text.Length == 0)
        {
            Assert.Empty(records);
            return (null, records);
        }
        using var advisory = JsonDocument.Parse(text);
        var specific = advisory.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", specific.GetProperty("hookEventName").GetString());
        Assert.False(specific.TryGetProperty("permissionDecision", out _));
        Assert.Equal(tool, Assert.Single(records));
        return (specific.GetProperty("additionalContext").GetString(), records);
    }

    private static void AssertReminder(string? context) =>
        Assert.Contains("direct SolidWorks COM", Assert.IsType<string>(context), StringComparison.Ordinal);

    private static string AssertWriteWarning(string? context)
    {
        var text = Assert.IsType<string>(context);
        Assert.Contains("rollback state", text, StringComparison.Ordinal);
        Assert.Contains("ask the user", text, StringComparison.Ordinal);
        Assert.Contains("sw_status.writeCapabilities", text, StringComparison.Ordinal);
        return text;
    }

    [Theory]
    [InlineData("Bash", "python -c 'import win32com.client'", true)]
    [InlineData("PowerShell", "New-Object -ComObject SldWorks.Application.34", true)]
    [InlineData("Bash", "powershell -Command GetActiveObject", true)]
    [InlineData("Bash", "cscript.exe //nologo scripts/solidworks-probe.vbs", true)]
    [InlineData("Bash", "cscript.exe //nologo scripts/other.vbs", false)]
    [InlineData("Bash", "git -C SW-Macro-Database status --short", false)]
    [InlineData("PowerShell", "Get-ChildItem docs", false)]
    [InlineData("Bash", "python -m pytest tests", false)]
    public void Both_shell_hooks_remind_without_a_permission_decision(string tool, string command, bool warn)
    {
        foreach (var client in new[] { "claude-code", "codex" })
        {
            // Codex sends the canonical Bash hook name for its shell on either platform.
            var (context, _) = Hook(client == "codex" ? "Bash" : tool, command, client, sessionState: false);
            if (warn)
                AssertReminder(context);
            else
                Assert.Null(context);
        }
    }

    [Theory]
    [InlineData("Bash", "grep -n \"GetActiveObject\\|Dispatch(\" some/swcom.py")]
    [InlineData("Bash", "sed -n '1,120p' some/swcom.py")]
    [InlineData("Bash", "rg -n 'win32com|SldWorks.Application' tools && cat swcom.py | head -40")]
    [InlineData("Bash", "git grep -n EditSketch -- '*.py'; git show HEAD~1:tools/swcom.py | grep -n doc.EditSketch")]
    [InlineData("Bash", "grep -rn 'model.EditSketch()\\|doc.AddDimension2' . 2>/dev/null | head")]
    [InlineData("PowerShell", "Select-String -Pattern 'GetActiveObject','\\.EditSketch\\(' -Path tools\\swcom.py")]
    [InlineData("PowerShell", "Get-Content tools\\swcom.py | Select-String win32com")]
    public void Reading_or_searching_source_text_is_not_automation(string tool, string command)
    {
        foreach (var client in new[] { "claude-code", "codex" })
            Assert.Null(Hook(client == "codex" ? "Bash" : tool, command, client, sessionState: false).Context);
    }

    [Theory]
    [InlineData("grep -n GetActiveObject swcom.py && python -c 'import win32com.client'")]
    [InlineData("echo 'import win32com.client' | python -")]
    [InlineData("cat swcom.py | python - --attach GetActiveObject")]
    public void Automation_next_to_a_text_reader_still_counts(string command)
    {
        AssertReminder(Hook("Bash", command, sessionState: false).Context);
    }

    [Fact]
    public void The_reminder_comes_once_per_session_per_client()
    {
        const string command = "python -c 'import win32com.client'";
        AssertReminder(Hook("Bash", command, session: "s1").Context);
        Assert.Null(Hook("Bash", command, session: "s1").Context);
        Assert.Null(Hook("Bash", "python -c 'GetActiveObject(1)'", session: "s1").Context);
        AssertReminder(Hook("Bash", command, session: "s2").Context);
        AssertReminder(Hook("Bash", command, client: "codex", session: "s1").Context);
    }

    [Fact]
    public void Without_a_session_id_or_state_folder_every_call_is_reminded()
    {
        const string command = "python -c 'import win32com.client'";
        AssertReminder(Hook("Bash", command).Context);
        AssertReminder(Hook("Bash", command).Context);
        AssertReminder(Hook("Bash", command, session: "s1", sessionState: false).Context);
        AssertReminder(Hook("Bash", command, session: "s1", sessionState: false).Context);
    }

    [Fact]
    public void Session_markers_are_bounded()
    {
        Directory.CreateDirectory(Sessions);
        var old = DateTime.UtcNow.AddDays(-1);
        for (var i = 0; i < ShellComWarning.MaxSessionMarkers + 40; i++)
        {
            var marker = Path.Combine(Sessions, "old" + i);
            File.WriteAllBytes(marker, []);
            File.SetLastWriteTimeUtc(marker, old.AddSeconds(i));
        }
        AssertReminder(Hook("Bash", "python -c 'import win32com.client'", session: "new").Context);
        var left = Directory.GetFiles(Sessions);
        Assert.Equal(ShellComWarning.MaxSessionMarkers, left.Length);
        Assert.DoesNotContain(left, path => Path.GetFileName(path) == "old0");
        Assert.Null(Hook("Bash", "python -c 'import win32com.client'", session: "new").Context);
    }

    [Fact]
    public void The_opt_out_file_silences_the_reminder_but_not_the_write_warning()
    {
        var project = Project();
        var nested = Path.Combine(project, "src", "tools");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(project, ShellComWarning.OptOutFileName), "native COM authorized for the gear job");

        Assert.Null(Hook("Bash", "python -c 'import win32com.client'", cwd: nested, sessionState: false).Context);
        AssertWriteWarning(Hook("Bash", "python -c 'import win32com.client; doc.EditSketch()'", cwd: nested, sessionState: false).Context);
        AssertReminder(Hook("Bash", "python -c 'import win32com.client'", cwd: Project("other"), sessionState: false).Context);
    }

    [Fact]
    public void Write_calls_in_the_command_warn_every_time_with_the_reason()
    {
        const string command = "python -c \"import win32com.client as c; d = c.GetActiveObject('SldWorks.Application').ActiveDoc; d.EditSketch(); d.AddDimension2(0, 0, 0)\"";
        var first = AssertWriteWarning(Hook("Bash", command, session: "s1").Context);
        Assert.Contains("EditSketch, AddDimension2; in the command", first, StringComparison.Ordinal);
        AssertWriteWarning(Hook("Bash", command, session: "s1").Context);
        AssertWriteWarning(Hook("Bash", command, client: "codex", session: "s1").Context);
    }

    [Theory]
    [InlineData("Bash", "python edit.py", "edit.py", "doc.EditSketch()\ndoc.AddDimension2(0.01, 0, 0)\n", "EditSketch, AddDimension2")]
    [InlineData("Bash", "cd jobs && py -3 plane.py --part a", "jobs/plane.py", "m.FeatureManager.InsertRefPlane(8, 0.01, 0, 0, 0, 0)\nm.ChangeSketchPlane()\n", "InsertRefPlane, ChangeSketchPlane")]
    [InlineData("Bash", "cscript //nologo edit.vbs", "edit.vbs", "Set swApp = CreateObject(\"SldWorks.Application\")\nswModel.EditRebuild3\nswModel.Save3 1, e, w\n", "EditRebuild3, Save3")]
    [InlineData("PowerShell", "powershell -NoProfile -ExecutionPolicy Bypass -File .\\edit.ps1", "edit.ps1", "$fm = $doc.FeatureManager\n$fm.FeatureExtrusion3($true)\n", "FeatureExtrusion3")]
    [InlineData("Bash", "./edit.py", "edit.py", "swModel.SaveAs('x.sldprt')\n", "SaveAs")]
    public void Write_calls_in_a_local_script_it_runs_warn(string tool, string command, string script, string content, string members)
    {
        var project = Project();
        Script(project, script, content);
        var text = AssertWriteWarning(Hook(tool, command, cwd: project).Context);
        Assert.Contains($"({members}; in {Path.GetFileName(script)})", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bash", "python -c \"m = sw.ActiveDoc; m.editsketch(); m.adddimension2(0, 0, 0)\"", "editsketch, adddimension2")]
    [InlineData("Bash", "printf 'm.EditSketch()\\n' > job.py && python job.py", "EditSketch")]
    [InlineData("PowerShell", "$note = @'\n'@\n$m.EditSketch()", "EditSketch")]
    [InlineData("Bash", "python -c \"fm = doc.FeatureManager; fm.FeatureExtrusion3(True)\"", "FeatureExtrusion3")]
    [InlineData("Bash", "python -c \"m.featureextrusion3(True); m.insertsketch(True)\"", "featureextrusion3, insertsketch")]
    public void Lower_case_calls_script_writes_and_here_strings_are_seen(string tool, string command, string members)
    {
        var text = AssertWriteWarning(Hook(tool, command, sessionState: false).Context);
        Assert.Contains($"({members}; in the command)", text, StringComparison.Ordinal);
    }

    // A junction needs no symbolic-link privilege, so these run without Developer Mode.
    private static bool TryJunction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "/c", "mklink", "/J", link, target })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }

    private static string? VolumeGuidPath(string drive)
    {
        var start = new ProcessStartInfo("mountvol.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(drive);
        start.ArgumentList.Add("/L");
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode == 0 && text.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ? text : null;
    }

    [Fact]
    public void A_local_junction_along_the_path_is_followed()
    {
        var project = Project();
        var real = Path.Combine(project, "real");
        var script = Script(real, "edit.py", "doc.EditSketch()\n");
        var linked = Path.Combine(project, "linked");
        if (!TryJunction(linked, real))
            Assert.Skip("mklink /J failed here.");
        try
        {
            Assert.Equal(script, new HookPaths(null).RealPath(Path.Combine(linked, "edit.py")));
            AssertWriteWarning(Hook("Bash", "python linked/edit.py", cwd: project, sessionState: false).Context);
            File.WriteAllText(Path.Combine(project, ShellComWarning.OptOutFileName), "");
            Assert.Null(Hook("Bash", "python -c 'import win32com.client'", cwd: linked, sessionState: false).Context);
        }
        finally
        {
            Directory.Delete(linked);
        }
    }

    [Fact]
    public void A_junction_to_a_path_that_is_not_a_drive_path_is_never_followed()
    {
        // A junction to the same disk by its volume GUID path: real and readable, but its target is
        // judged before it is opened, and only drive paths (and the WSL root) count as local.
        var project = Project();
        var script = Script(project, "edit.py", "doc.EditSketch()\n");
        var root = Path.GetPathRoot(project)!;
        if (VolumeGuidPath(root) is not { } volume)
        {
            Assert.Skip("mountvol gave no volume GUID path here.");
            return;
        }
        var link = Path.Combine(project, "vol");
        if (!TryJunction(link, volume))
            Assert.Skip("mklink /J to a volume GUID path failed here.");
        try
        {
            var through = Path.Combine(link, Path.GetRelativePath(root, script));
            Assert.True(File.Exists(through));
            Assert.Null(new HookPaths(null).RealPath(through));
            Assert.Null(Hook("Bash", $"python '{through}'", cwd: project, sessionState: false).Context);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public void A_missing_path_has_no_real_path()
    {
        Assert.Null(new HookPaths(null).RealPath(Path.Combine(Project(), "missing", "edit.py")));
    }

    [Fact]
    public void Concurrent_hooks_of_one_session_remind_once()
    {
        var context = new ShellHookContext("claude-code", Sessions);
        var firsts = 0;
        Parallel.For(0, 16, _ =>
        {
            if (ShellComWarning.FirstInSession(context, "busy"))
                Interlocked.Increment(ref firsts);
        });
        Assert.Equal(1, firsts);
    }

    [Fact]
    public void A_link_to_a_local_script_is_followed()
    {
        var project = Project();
        var target = Script(project, "real.py", "doc.EditSketch()\n");
        try
        {
            File.CreateSymbolicLink(Path.Combine(project, "link.py"), target);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Creating symbolic links needs Developer Mode or elevation here: " + error.Message);
        }
        AssertWriteWarning(Hook("Bash", "python link.py", cwd: project, sessionState: false).Context);
    }

    [Fact]
    public void A_script_that_only_binds_to_COM_gets_the_reminder()
    {
        var project = Project();
        Script(project, "probe.py", "import win32com.client\nsw = win32com.client.GetActiveObject('SldWorks.Application')\nprint(sw.RevisionNumber())\n");
        AssertReminder(Hook("Bash", "python probe.py", cwd: project, sessionState: false).Context);
        Assert.Null(Hook("Bash", "python other.py", cwd: project, sessionState: false).Context);
    }

    [Theory]
    [InlineData("wb = excel.Workbooks.Add()\nwb.SaveAs('report.xlsx')\nitems.Insert(0, 'x')\nlines.InsertRange(0, more)\n")]
    [InlineData("parts = []\nparts.insert(0, 'a')\nprint(doc.FeatureByName('Boss'))\nfm = doc.FeatureManager\n")]
    [InlineData("from sklearn.feature_extraction import FeatureHasher\nh = fe.FeatureHasher(n_features=8)\n")]
    [InlineData("cube.add_dimension('time')\n")]
    [InlineData("note = 'EditSketch then AddDimension2, as the old macro did'\n")]
    public void Generic_names_reads_and_prose_are_not_write_calls(string content)
    {
        var project = Project();
        Script(project, "job.py", content);
        Assert.Null(Hook("Bash", "python job.py", cwd: project, sessionState: false).Context);
    }

    [Fact]
    public void Only_the_start_of_a_large_script_is_read()
    {
        var project = Project();
        Script(project, "big.py", new string('#', HookPaths.MaxTextChars) + "\ndoc.EditSketch()\n");
        Assert.Null(Hook("Bash", "python big.py", cwd: project, sessionState: false).Context);
        Script(project, "small.py", "doc.EditSketch()\n" + new string('#', HookPaths.MaxTextChars));
        AssertWriteWarning(Hook("Bash", "python small.py", cwd: project, sessionState: false).Context);
    }

    [Fact]
    public void A_script_path_written_as_WSL_sees_it_is_read_through_the_drive()
    {
        var project = Project();
        Script(project, "edit.py", "doc.EditSketch()\n");
        var posix = "/mnt/" + char.ToLowerInvariant(project[0]) + project[2..].Replace('\\', '/');
        AssertWriteWarning(Hook("Bash", $"python3 '{posix}/edit.py'", cwd: "/home/u", sessionState: false, wslRoot: @"\\wsl.localhost\Test\").Context);
        AssertWriteWarning(Hook("Bash", "python3 edit.py", cwd: posix, sessionState: false, wslRoot: @"\\wsl.localhost\Test\").Context);
    }

    [Theory]
    [InlineData("auto", true)]
    [InlineData("ask", false)]
    [InlineData("guarded", false)]
    [InlineData(null, false)]
    public void In_Auto_the_raw_COM_advisories_name_the_unrestricted_snippet(string? mode, bool named)
    {
        // SPEC/11 §10 item 3: the write warning stays in every mode; Auto adds the SW-Agent route that does the same job.
        var project = Project();
        Script(project, "edit.py", "doc.EditSketch()\n");
        var warning = AssertWriteWarning(Hook("Bash", "python edit.py", cwd: project, sessionState: false, safetyMode: mode).Context);
        Assert.Equal(named, warning.Contains(ShellComWarning.AutoText, StringComparison.Ordinal));
        var reminder = Hook("Bash", "python -c 'import win32com.client'", session: "auto-" + mode, safetyMode: mode).Context;
        AssertReminder(reminder);
        Assert.Equal(named, reminder!.Contains("effects \"unrestricted\"", StringComparison.Ordinal));
    }

    [Fact]
    public void The_hook_reads_the_mode_the_bridge_holds_from_status_json_and_tolerates_a_bad_file()
    {
        var root = new SwAgent.Core.DataRoot(_scratch.CreateSubdirectory("data").FullName);
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        string Status(string mode, DateTimeOffset asOf, string state = "ready") =>
            new System.Text.Json.Nodes.JsonObject
            {
                ["schema"] = 1,
                ["asOf"] = asOf.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["solidWorks"] = new System.Text.Json.Nodes.JsonObject { ["state"] = state },
                ["safetyMode"] = new System.Text.Json.Nodes.JsonObject { ["mode"] = mode, ["since"] = null },
            }.ToJsonString();
        Assert.Null(ShellComWarning.ReadSafetyMode(null, now));
        Assert.Null(ShellComWarning.ReadSafetyMode(root, now));
        File.WriteAllText(root.StatusJsonPath, Status("auto", now.AddSeconds(-5)));
        Assert.Equal("auto", ShellComWarning.ReadSafetyMode(root, now));
        // SPEC/11 S6 acceptance: settings.json asked for an Auto this build's tray had not confirmed, so the bridge held Guarded,
        // and the hook told a Guarded session to use an unrestricted snippet. The status file holds the mode in effect.
        File.WriteAllText(root.SettingsJsonPath, """{"safetyMode": "auto", "safetyModeAutoConfirmedVersion": 0}""");
        File.WriteAllText(root.StatusJsonPath, Status("guarded", now));
        Assert.Equal("guarded", ShellComWarning.ReadSafetyMode(root, now));
        // A stopped bridge's last file, or a stale one (a crash, an update not yet started), says nothing about the next bridge.
        File.WriteAllText(root.StatusJsonPath, Status("auto", now, "stopped"));
        Assert.Null(ShellComWarning.ReadSafetyMode(root, now));
        File.WriteAllText(root.StatusJsonPath, Status("auto", now - ShellComWarning.StatusFreshness - TimeSpan.FromSeconds(1)));
        Assert.Null(ShellComWarning.ReadSafetyMode(root, now));
        File.WriteAllText(root.StatusJsonPath, Status("auto", now - ShellComWarning.StatusFreshness));
        Assert.Equal("auto", ShellComWarning.ReadSafetyMode(root, now));
        File.WriteAllText(root.StatusJsonPath, """{"schema": 1, "safetyMode": {"mode": "auto"}}""");
        Assert.Null(ShellComWarning.ReadSafetyMode(root, now));
        File.WriteAllText(root.StatusJsonPath, "{\"schema\": 1, \"asOf\": \"" + now.ToString("O", System.Globalization.CultureInfo.InvariantCulture) + "\"}");
        Assert.Null(ShellComWarning.ReadSafetyMode(root, now));
        File.WriteAllText(root.StatusJsonPath, "{ not json");
        Assert.Null(ShellComWarning.ReadSafetyMode(root, now));
        File.WriteAllText(root.StatusJsonPath, "[]");
        Assert.Null(ShellComWarning.ReadSafetyMode(root, now));
    }

    [Fact]
    public void Malformed_advisory_input_stays_silent_and_non_blocking()
    {
        using var input = new MemoryStream("invalid"u8.ToArray());
        using var output = new StringWriter();
        Assert.Equal(0, ShellComWarning.Run(input, output, new ShellHookContext("claude-code")));
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void The_installed_shim_records_metadata_without_command_text()
    {
        var bin = _scratch.CreateSubdirectory("bin");
        var dataRoot = ShellComWarning.InstalledDataRoot(bin.FullName);
        Assert.NotNull(dataRoot);
        Assert.Null(ShellComWarning.InstalledDataRoot(_scratch.FullName));
        ShellComWarning.Record("codex", "Bash", dataRoot);
        var flags = Path.Combine(_scratch.FullName, "logs", "direct-com");
        var file = Assert.Single(Directory.EnumerateFiles(flags, "*.json"));
        using var record = JsonDocument.Parse(File.ReadAllBytes(file));
        Assert.Equal("direct_com", record.RootElement.GetProperty("flag").GetString());
        Assert.Equal("codex", record.RootElement.GetProperty("client").GetString());
        Assert.Equal("Bash", record.RootElement.GetProperty("tool").GetString());
        Assert.Equal(4, record.RootElement.EnumerateObject().Count());
        Assert.Equal(Path.Combine(_scratch.FullName, "hook-sessions"), dataRoot.HookSessionsDir);
    }
}
