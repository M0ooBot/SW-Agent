using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AgentNativeSaveDiskTests
{
    [Fact]
    public void Closed_native_publication_runs_the_exclusive_probe_before_the_rename_pin()
    {
        var directory = Directory.CreateTempSubdirectory("SwAgentNativePublication");
        try
        {
            const string leaf = "replacement.step";
            var original = Path.Combine(directory.FullName, leaf);
            var working = directory.CreateSubdirectory("work").FullName;
            File.WriteAllText(original, "synthetic opaque fixture");
            var cancel = TestContext.Current.CancellationToken;
            using var output = OutputDirectory.Pin(directory.FullName, FileObjectIdentity.ReadDirectory(directory.FullName));
            using var work = OutputDirectory.Pin(working, FileObjectIdentity.ReadDirectory(working));
            using var snapshot = ClosedPartSnapshot.Capture(original, FileObjectIdentity.Read(original), working, cancel, neutral: true);
            var change = new StepOutputChange(output, work, leaf);
            var originalState = new OutputFileState(snapshot.Baseline.Identity, snapshot.Baseline.Length, snapshot.Baseline.Sha256);
            var manifest = change.BackUp("c_00000000000000000000000001", original, snapshot.Baseline,
                snapshot.BackupState, snapshot.ModifiedUtc, originalState);
            var stage = Path.Combine(working, StepOutputChange.StorageLeaf(StepOutputChange.StagedLeaf, leaf));
            File.WriteAllText(stage, "synthetic edited fixture");

            WritePreflight.RequireFileAvailable(original);
            manifest = change.Publish(manifest, () =>
            {
                Assert.Equal(snapshot.Baseline.Identity, output.Find(leaf));
                var observed = snapshot.VerifySource(cancel);
                Assert.True(observed.IsUnchanged(snapshot.Baseline), string.Join(" ", observed.Findings.Select(finding => finding.Evidence)));
                Assert.Throws<IOException>(() => WritePreflight.RequireFileAvailable(original));
            });
            manifest = change.Verify(manifest, snapshot.VerifyCopies);

            Assert.Equal(OutputChangeStage.Verified, manifest.Stage);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void An_owned_native_destination_can_be_copied_with_a_writable_handle_open()
    {
        var directory = Directory.CreateTempSubdirectory("SwAgentNativeSave");
        try
        {
            var file = Path.Combine(directory.FullName, "native.bin");
            var verification = Path.Combine(directory.FullName, "verified.bin");
            File.WriteAllText(file, "saved");
            var identity = FileObjectIdentity.Read(file);
            using var output = OutputDirectory.Pin(directory.FullName, FileObjectIdentity.ReadDirectory(directory.FullName));
            using var owned = output.PinForInPlaceEdit("native.bin", identity);
            using var writer = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var cancel = TestContext.Current.CancellationToken;
            using var watch = FileWriteObservation.Arm([file], cancel);
            watch.CaptureBaseline(cancel);

            ClosedPartSnapshot.Copy(file, verification);
            Assert.Equal(FileFingerprint.Read(file).Sha256, FileFingerprint.Read(verification).Sha256);
            var tree = StepOutputInventory.Read(output, new HashSet<FileObjectIdentity>(), cancel, allowObservedBackup: true);
            var native = Assert.Single(tree, entry => entry.RelativePath == "native.bin");
            Assert.Equal(FileFingerprint.Read(file).Sha256, native.Sha256);
            Assert.Empty(watch.Verify(cancel));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("new-path")]
    [InlineData("new-kind")]
    [InlineData("new-identity")]
    public void Observed_tree_rejects_members_outside_initial_coverage_before_hashing(string change)
    {
        var scratch = Directory.CreateTempSubdirectory("SwAgentObservedTree");
        try
        {
            var folder = scratch.CreateSubdirectory("output").FullName;
            var destination = Path.Combine(folder, "member.bin");
            var cancel = TestContext.Current.CancellationToken;
            File.WriteAllText(destination, "original");
            using var output = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
            var initial = WritePreflight.Inventory(folder, new HashSet<FileObjectIdentity>(), cancel);
            using var watcher = FileWriteObservation.ArmTree([destination], [folder], cancel);
            watcher.CaptureBaseline(cancel);
            var stable = StepOutputInventory.Read(output, new HashSet<FileObjectIdentity>(), cancel, allowObservedBackup: true,
                validateBeforeRead: current => AgentFirstSaveSet.RequireSameCoverage(initial, current));
            Assert.Single(stable);
            Assert.Empty(watcher.Verify(cancel));

            if (change != "new-path")
                File.Move(destination, Path.Combine(scratch.FullName, "old.bin"));
            if (change == "new-kind")
                Directory.CreateDirectory(destination);
            else
                File.WriteAllText(change == "new-path" ? Path.Combine(folder, "unwatched.bin") : destination, "later member");

            var refused = Assert.Throws<IOException>(() => StepOutputInventory.Read(output, new HashSet<FileObjectIdentity>(), cancel,
                allowObservedBackup: true, validateBeforeRead: current => AgentFirstSaveSet.RequireSameCoverage(initial, current)));
            Assert.Contains("coverage changed before the output tree could be hashed", refused.Message, StringComparison.Ordinal);
        }
        finally { scratch.Delete(recursive: true); }
    }

    [Fact]
    public void A_checkpoint_backup_pin_refuses_a_competing_write_for_the_duration_of_the_close_boundary()
    {
        var directory = Directory.CreateTempSubdirectory("SwAgentCheckpointPin");
        try
        {
            var file = Path.Combine(directory.FullName, "checkpoint.bin");
            File.WriteAllText(file, "checkpoint");
            using var output = OutputDirectory.Pin(directory.FullName, FileObjectIdentity.ReadDirectory(directory.FullName));
            using var checkpoint = output.OpenForBackup("checkpoint.bin");

            Assert.Throws<IOException>(() =>
            {
                using var writer = File.Open(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            });
            Assert.Equal(checkpoint.State, checkpoint.ReadCurrentState());
        }
        finally { directory.Delete(recursive: true); }
    }
}
