using System.Diagnostics;
using SwAgent.Core;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class WritePreflightTests
{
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
