using System.Diagnostics;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using SwAgent.Win32.Processes;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class WritePreflightTests
{
    [Fact]
    public void Ownership_roster_checks_each_accessible_registration_and_identifies_unreachable_processes()
    {
        var time = DateTimeOffset.UnixEpoch;
        ProcessFacts[] processes =
        [
            new(10, time, null, null, TokenElevation.NotElevated),
            new(20, time.AddSeconds(1), null, null, TokenElevation.NotElevated),
            new(30, time.AddSeconds(2), null, null, TokenElevation.Elevated),
        ];
        var registered = new HashSet<int> { 10, 20, 40 };
        var inventory = WriteOwnership.Classify(processes, registered, InstanceSelection.None);
        Assert.Equal([10, 20, 30, 40], inventory.Select(value => value.Pid));
        Assert.All(inventory.Take(2), value => Assert.True(value.MayBind));
        Assert.False(inventory[2].MayBind);
        Assert.Contains("elevated", inventory[2].Problem, StringComparison.Ordinal);
        Assert.False(inventory[3].MayBind);
        Assert.Contains("generation", inventory[3].Problem, StringComparison.Ordinal);

        var selection = new InstanceSelection(new SelectionMessage([new(20, time.AddSeconds(1))],
            AllowedOnly: [new(10, time), new(20, time.AddSeconds(1)), new(30, time)]));
        var restricted = WriteOwnership.Classify(processes, registered, selection);
        Assert.Equal([10, 20], restricted.Select(value => value.Pid));
        Assert.True(restricted[0].MayBind);
        Assert.False(restricted[1].MayBind);
        Assert.Contains("another slot", restricted[1].Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_exact_reserved_private_generation_can_supply_a_scoped_inventory()
    {
        var study = new InstanceRef(30, DateTimeOffset.UnixEpoch.AddSeconds(2));
        var interactive = new InstanceRef(10, DateTimeOffset.UnixEpoch);
        var selection = new InstanceSelection(new SelectionMessage([study], AllowedOnly: [interactive]));
        ProcessFacts[] processes =
        [
            new(interactive.Pid, interactive.Start, null, null, TokenElevation.NotElevated),
            new(study.Pid, study.Start, null, null, TokenElevation.NotElevated),
            new(40, study.Start, null, null, TokenElevation.AccessDenied),
        ];
        var visible = new HashSet<int> { interactive.Pid };
        var peers = WriteOwnership.Classify(processes, visible, selection, study);
        var privatePeer = Assert.Single(peers, peer => peer.Pid == study.Pid);
        Assert.True(WriteOwnership.IsScopedPeer(privatePeer, selection, study));
        Assert.False(WriteOwnership.IsScopedPeer(privatePeer with { Registered = true }, selection, study));
        Assert.False(WriteOwnership.IsScopedPeer(privatePeer with { Started = study.Start.AddTicks(1) }, selection, study));
        Assert.False(WriteOwnership.IsScopedPeer(privatePeer, InstanceSelection.None, study));

        var ordinary = WriteOwnership.Classify(processes, visible, new InstanceSelection(new SelectionMessage([study])), study);
        var unrelated = Assert.Single(ordinary, peer => peer.Pid == 40);
        Assert.False(WriteOwnership.IsScopedPeer(unrelated, selection, study));
        Assert.False(unrelated.MayBind);
        Assert.Contains("inaccessible", unrelated.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Exclusive_preflight_names_an_in_use_target_then_accepts_the_same_file_when_closed()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentExclusiveScope");
        try
        {
            var path = Path.Combine(folder.FullName, "target.step");
            File.WriteAllText(path, "ordinary test bytes");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var refusal = Assert.Throws<IOException>(() => WritePreflight.RequireFileAvailable(path));
                Assert.Contains(path, refusal.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("exclusively", refusal.Message, StringComparison.Ordinal);
            }
            WritePreflight.RequireFileAvailable(path);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Backup_preflight_pins_the_configured_root_without_creating_backups()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentBackupScope");
        try
        {
            var data = new DataRoot(folder.FullName);
            var output = FileObjectIdentity.ReadDirectory(folder.FullName);
            WritePreflight.RequireBackupCapability(data, output, backupBytes: 0);
            Assert.False(Directory.Exists(data.BackupsDir));

            var drive = new DriveInfo(Path.GetPathRoot(folder.FullName)!);
            var backupLargerThanHalfTheVolume = drive.TotalSize / 2 + 1;
            var refused = Assert.Throws<IOException>(() =>
                WritePreflight.RequireBackupCapability(data, output, backupLargerThanHalfTheVolume));
            Assert.Contains("twice the expected backup size", refused.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(data.BackupsDir));

            Directory.CreateDirectory(data.BackupsDir);
            WritePreflight.RequireBackupCapability(data, output, backupBytes: 0);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Backup_preflight_reports_an_existing_non_directory_backup_path()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentBackupScope");
        try
        {
            var data = new DataRoot(folder.FullName);
            File.WriteAllText(data.BackupsDir, "occupied");
            var output = FileObjectIdentity.ReadDirectory(folder.FullName);
            var refusal = Assert.Throws<IOException>(() => WritePreflight.RequireBackupCapability(data, output, backupBytes: 0));
            Assert.Contains(data.BackupsDir, refusal.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void Backup_preflight_refuses_a_redirected_data_root_before_creating_backups()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentBackupScope");
        var link = Path.Combine(folder.FullName, "redirected");
        try
        {
            var target = folder.CreateSubdirectory("ordinary");
            var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var argument in new[] { "/c", "mklink", "/J", link, target.FullName })
                start.ArgumentList.Add(argument);
            using var junction = Process.Start(start)!;
            junction.WaitForExit();
            Assert.True(junction.ExitCode == 0, junction.StandardError.ReadToEnd());

            Assert.Equal(target.FullName, WritePreflight.ResolveDeclaredPath(target.FullName, "Output folder"), StringComparer.OrdinalIgnoreCase);
            var alias = Assert.Throws<IOException>(() => WritePreflight.ResolveDeclaredPath(link, "Output folder"));
            Assert.Contains(link, alias.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(target.FullName, alias.Message, StringComparison.OrdinalIgnoreCase);
            var data = new DataRoot(link);
            var output = FileObjectIdentity.ReadDirectory(target.FullName);
            var refusal = Assert.Throws<IOException>(() => WritePreflight.RequireBackupCapability(data, output, backupBytes: 0));
            Assert.Contains(link, refusal.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(target.FullName, "backups")));
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Output_inventory_includes_existing_file_and_directory_identities()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentExportScope");
        try
        {
            var nested = folder.CreateSubdirectory("nested");
            var step = Path.Combine(nested.FullName, "existing.step");
            File.WriteAllText(step, "original contents");
            var token = TestContext.Current.CancellationToken;
            var inventory = WritePreflight.Inventory(folder.FullName, new HashSet<FileObjectIdentity>(), token);
            Assert.Collection(inventory, item =>
            {
                Assert.True(item.Directory);
                Assert.Equal(nested.FullName, item.Path, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(FileObjectIdentity.ReadDirectory(nested.FullName), item.Identity);
            }, item =>
            {
                Assert.False(item.Directory);
                Assert.Equal(step, item.Path, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(FileObjectIdentity.Read(step), item.Identity);
                Assert.Equal(new FileInfo(step).Length, item.Length);
            });
            Assert.NotEqual(FileObjectIdentity.ReadDirectory(folder.FullName), inventory[0].Identity);

            var protectedFiles = new HashSet<FileObjectIdentity> { FileObjectIdentity.Read(step) };
            var refusal = Assert.Throws<IOException>(() => WritePreflight.Inventory(folder.FullName, protectedFiles, token));
            Assert.Contains("physical alias", refusal.Message, StringComparison.Ordinal);
        }
        finally { folder.Delete(recursive: true); }
    }
}
