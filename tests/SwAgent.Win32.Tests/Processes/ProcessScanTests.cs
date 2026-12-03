using System.Diagnostics;
using SwAgent.Win32.Processes;
using SwAgent.Win32.Windows;
using Xunit;

namespace SwAgent.Win32.Tests.Processes;

/// <summary>The process reads on this test process and its session (read-only).</summary>
public sealed class ProcessScanTests
{
    [Fact]
    public void Module_inventory_is_bound_to_the_exact_running_generation()
    {
        int pid = Environment.ProcessId;
        var started = Assert.IsType<DateTimeOffset>(ProcessScan.StartTimeOf(pid));
        var modules = ProcessScan.LoadedModulePaths(pid, started);
        Assert.Contains(modules, path => string.Equals(Path.GetFileName(path), "kernel32.dll", StringComparison.OrdinalIgnoreCase));
        Assert.Throws<IOException>(() => ProcessScan.LoadedModulePaths(pid, started.AddSeconds(-1)));
    }

    [Fact]
    public void This_process_reads_with_its_image_version_start_and_elevation()
    {
        using var self = Process.GetCurrentProcess();
        var facts = ProcessScan.Read(self.Id);

        Assert.Equal(self.Id, facts.Pid);
        Assert.Equal(new DateTimeOffset(self.StartTime.ToUniversalTime(), TimeSpan.Zero), facts.Start); // the journal's key form
        Assert.Equal(facts.Start, ProcessScan.StartTimeOf(self.Id));
        Assert.NotNull(facts.ExePath);
        Assert.True(File.Exists(facts.ExePath), facts.ExePath);
        Assert.Equal(ProcessScan.SelfElevated() ? TokenElevation.Elevated : TokenElevation.NotElevated, facts.Elevation);
    }

    [Fact]
    public void Processes_of_an_executable_in_this_session_are_found_by_name()
    {
        using var self = Process.GetCurrentProcess();
        var found = ProcessScan.InSession(self.ProcessName);
        Assert.Contains(found, f => f.Pid == self.Id);
        Assert.Empty(ProcessScan.InSession("SwAgentNoSuchProcess" + Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void A_process_that_does_not_run_has_no_facts_but_does_not_throw()
    {
        var facts = ProcessScan.Read(int.MaxValue - 1);
        Assert.Null(facts.Start);
        Assert.Null(facts.ExePath);
        Assert.Null(ProcessScan.StartTimeOf(int.MaxValue - 1));
    }

    [Fact]
    public void The_major_of_the_file_version_is_read()
    {
        Assert.Equal(34, new ProcessFacts(1, null, null, "34.1.0.53", TokenElevation.Unknown).ExeMajor);
        Assert.Null(new ProcessFacts(1, null, null, null, TokenElevation.Unknown).ExeMajor);
    }

    [Fact]
    public void Main_window_titles_come_from_shown_unowned_windows_in_z_order()
    {
        TopWindow[] windows =
        [
            new(0x10, 7, 0x20, 0x20, Visible: true, Enabled: true, Iconic: false, "#32770"),
            new(0x11, 7, 0, 0x11, Visible: false, Enabled: true, Iconic: false, "Hidden"),
            new(0x20, 7, 0, 0x20, Visible: true, Enabled: false, Iconic: false, "Frame"),
            new(0x30, 8, 0, 0x30, Visible: true, Enabled: true, Iconic: false, "Other"),
        ];
        var titles = WindowSnapshot.MainWindowTitles(windows);
        Assert.Equal([7, 8], titles.Keys.Order());
    }
}
