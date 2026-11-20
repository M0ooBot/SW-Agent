using SwAgent.Host.Jobs;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class StepOutputBackupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("swagent-output-tree-");

    [Fact]
    public async Task A_concurrent_transient_namespace_change_is_reported_without_attributing_it_to_the_script()
    {
        using var output = CreateRoot("output");
        var selected = Path.Combine(output.Path, "selected.step");
        var temporary = Path.Combine(output.Path, "unrelated");
        using var observed = FileWriteObservation.ArmDirectories([output.Path], TestContext.Current.CancellationToken);
        observed.CaptureBaseline(TestContext.Current.CancellationToken);
        await Task.Run(() =>
        {
            Directory.CreateDirectory(temporary);
            Directory.Delete(temporary);
        }, TestContext.Current.CancellationToken);

        var notices = new List<JobFinding>();
        var error = Assert.Throws<IOException>(() => ClosedStepAct.RequireCompleteScriptObservation(
            observed.Verify(TestContext.Current.CancellationToken), notices.Add));
        Assert.Contains("does not identify the writer", error.Message, StringComparison.Ordinal);
        Assert.NotEmpty(notices);
        Assert.All(notices, notice =>
        {
            Assert.Equal("changedDuringJob", notice.Kind);
            Assert.Equal(output.Path, notice.Path);
        });
        Assert.False(File.Exists(selected));
        Assert.False(Directory.Exists(temporary));
    }

    [Fact]
    public void Tree_backup_records_independently_copied_nested_files_and_reports_unrelated_edits()
    {
        using var output = CreateRoot("output");
        using var backup = CreateRoot("backup");
        using var child = output.CreateChild("z_nested");
        var sibling = Path.Combine(child.Path, "notes.txt");
        File.WriteAllText(sibling, "approved sibling bytes");
        File.WriteAllText(Path.Combine(output.Path, "first.txt"), "first sibling");
        File.WriteAllText(Path.Combine(output.Path, "selected.step"), "selected by transaction");
        var approved = StepOutputInventory.Read(output, new HashSet<FileObjectIdentity>(), CancellationToken.None);

        using var tree = StepOutputBackup.Capture(output, backup, "selected.step", new HashSet<FileObjectIdentity>(),
            approved, CancellationToken.None);
        Assert.Equal(3, tree.Entries.Count);
        var archived = Assert.Single(tree.Entries, entry => entry.Original.RelativePath == "z_nested\\notes.txt");
        var archivePath = Path.Combine(backup.Path, StepOutputBackup.ArchiveFolder, archived.ArchiveLeaf!);
        Assert.Equal("approved sibling bytes", File.ReadAllText(archivePath));
        Assert.NotEqual(FileObjectIdentity.Read(sibling), archived.ArchiveState!.Identity);
        Assert.Empty(tree.FindChanges(CancellationToken.None));

        File.WriteAllText(sibling, "later sibling edit");
        var newName = Path.Combine(child.Path, "new name.txt");
        File.WriteAllText(newName, "later creation");
        var changes = tree.FindChanges(CancellationToken.None);
        Assert.Contains(changes, finding => finding.Kind == "changedDuringJob" && finding.Path == sibling);
        Assert.Contains(changes, finding => finding.Path == newName);
        tree.VerifyArchive(CancellationToken.None);
        Assert.Equal("later sibling edit", File.ReadAllText(sibling));
        Assert.Equal("later creation", File.ReadAllText(newName));
        Assert.Equal("approved sibling bytes", File.ReadAllText(archivePath));
    }

    [Fact]
    public void A_same_byte_sibling_replacement_after_approval_prevents_backup_admission()
    {
        using var output = CreateRoot("output");
        using var backup = CreateRoot("backup");
        var sibling = Path.Combine(output.Path, "sibling.txt");
        File.WriteAllText(sibling, "same bytes");
        var approved = StepOutputInventory.Read(output, new HashSet<FileObjectIdentity>(), CancellationToken.None);
        var replacement = Path.Combine(_root.FullName, "replacement.txt");
        File.WriteAllText(replacement, "same bytes");
        File.Move(replacement, sibling, overwrite: true);
        Assert.Throws<IOException>(() => StepOutputBackup.Capture(output, backup, "selected.step",
            new HashSet<FileObjectIdentity>(), approved, CancellationToken.None));
        Assert.Equal("same bytes", File.ReadAllText(sibling));
    }

    [Fact]
    public void Publication_ignores_its_own_selected_name_change_and_undo_preserves_an_edited_sibling()
    {
        using var output = CreateRoot("output");
        using var backup = CreateRoot("backup");
        using var undo = CreateRoot("undo");
        var sibling = Path.Combine(output.Path, "sibling.txt");
        var selected = Path.Combine(output.Path, "selected.step");
        File.WriteAllText(sibling, "original sibling");
        var protectedFiles = new HashSet<FileObjectIdentity>();
        var approved = StepOutputInventory.Read(output, protectedFiles, CancellationToken.None);
        using var tree = StepOutputBackup.Capture(output, backup, "selected.step", protectedFiles, approved, CancellationToken.None);
        var change = new StepOutputChange(output, backup, "selected.step");
        var staged = change.BackUp("change", "source", new(default, 1, "hash"), new(default, 1, "hash"),
            DateTime.UnixEpoch, null, tree);
        File.WriteAllText(Path.Combine(backup.Path, StepOutputChange.StagedLeaf), "exported artifact");
        var verified = change.Verify(change.Publish(staged, static () => { }), () =>
            Assert.Empty(tree.FindChanges(CancellationToken.None)));
        Assert.Single(change.Read().OutputTreeBackup!);

        File.WriteAllText(sibling, "user edit");
        var currentTree = StepOutputInventory.Read(output, protectedFiles, CancellationToken.None);
        using var restoreTree = StepOutputBackup.Capture(output, undo, "selected.step", protectedFiles, currentTree,
            CancellationToken.None);
        var restore = new StepOutputChange(output, undo, "selected.step");
        var restorable = restore.StageRestore("undo", verified, backup, verified.Staged, restoreTree);
        _ = restore.Verify(restore.Publish(restorable, static () => { }), () =>
            Assert.Empty(restoreTree.FindChanges(CancellationToken.None)));
        Assert.False(File.Exists(selected));
        Assert.Equal("user edit", File.ReadAllText(sibling));
    }

    [Fact]
    public void A_sibling_write_during_the_late_ownership_check_stops_displacement()
    {
        using var output = CreateRoot("output");
        using var backup = CreateRoot("backup");
        const string leaf = "selected.step";
        var sibling = Path.Combine(output.Path, "sibling.txt");
        var selected = Path.Combine(output.Path, leaf);
        File.WriteAllText(sibling, "approved sibling");
        File.WriteAllText(selected, "original STEP");
        OutputFileState original;
        using (var pinned = output.OpenForBackup(leaf))
            original = pinned.State;
        var protectedFiles = new HashSet<FileObjectIdentity>();
        var approved = StepOutputInventory.Read(output, protectedFiles, CancellationToken.None);
        using var tree = StepOutputBackup.Capture(output, backup, leaf, protectedFiles, approved, CancellationToken.None);
        var change = new StepOutputChange(output, backup, leaf);
        var staged = change.BackUp("change", "source", new(default, 1, "hash"), new(default, 1, "hash"),
            DateTime.UnixEpoch, original, tree);
        File.WriteAllText(Path.Combine(backup.Path, StepOutputChange.StagedLeaf), "exported artifact");

        List<JobFinding> findings = [];
        Assert.Throws<IOException>(() => change.Publish(staged, () =>
        {
            Assert.Empty(tree.FindChanges(CancellationToken.None));
            // Simulate an external write while the worker waits for the fresh ownership proof.
            File.WriteAllText(sibling, "later sibling write");
            tree.RequireCoverage(findings.Add, CancellationToken.None);
        }));
        Assert.Contains(findings, finding => finding.Kind == "changedDuringJob" && finding.Path == sibling);
        Assert.Equal("later sibling write", File.ReadAllText(sibling));
        Assert.Equal("original STEP", File.ReadAllText(selected));
        Assert.Equal(OutputChangeStage.Staged, change.Read().Stage);
    }

    private OutputDirectory CreateRoot(string name)
    {
        var path = _root.CreateSubdirectory(name).FullName;
        return OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
