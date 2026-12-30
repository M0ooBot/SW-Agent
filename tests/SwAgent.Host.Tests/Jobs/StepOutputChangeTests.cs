using System.Text.Json.Nodes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class StepOutputChangeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("swagent-step-transaction-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Publish_restore_and_undo_of_restore_round_trip_bytes_on_one_volume(bool existing)
    {
        using var output = NewDirectory("output");
        using var export = NewDirectory("export");
        using var undo = NewDirectory("undo");
        using var undoneUndo = NewDirectory("undone-undo");
        const string name = "part.step";
        var destination = Path.Combine(output.Path, name);
        if (existing)
            File.WriteAllText(destination, "original");
        var initial = existing ? ReadPinned(output, name) : null;
        var publication = new StepOutputChange(output, export, name);
        var published = BackUp(publication, "export", initial);
        File.WriteAllText(Path.Combine(export.Path, StepOutputChange.StagedLeaf), "exported");
        published = publication.Verify(publication.Publish(published, static () => { }), static () => { });
        Assert.Equal("exported", File.ReadAllText(destination));

        var firstRestore = new StepOutputChange(output, undo, name);
        var restored = firstRestore.StageRestore("undo", published, export, published.Staged);
        restored = firstRestore.Verify(firstRestore.Publish(restored, static () => { }), static () => { });
        if (existing)
            Assert.Equal("original", File.ReadAllText(destination));
        else
            Assert.False(File.Exists(destination));

        var secondRestore = new StepOutputChange(output, undoneUndo, name);
        var again = secondRestore.StageRestore("undone-undo", restored, undo, restored.Staged);
        again = secondRestore.Verify(secondRestore.Publish(again, static () => { }), static () => { });
        Assert.Equal("exported", File.ReadAllText(destination));
        Assert.Equal(OutputChangeStage.Verified, again.Stage);
    }

    // A change that failed before it moved anything needs no ownership walk: an open drawing or assembly that cannot be inspected
    // must not turn it into a conflict.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_recovery_with_nothing_published_does_not_ask_who_holds_the_folder(bool existing, bool staged)
    {
        const string name = "part.step";
        var data = new DataRoot(_root.CreateSubdirectory("data").FullName);
        using var output = NewDirectory("output");
        var backup = Path.Combine(data.BackupsDir, "export");
        Directory.CreateDirectory(backup);
        using var work = OutputDirectory.Pin(backup, FileObjectIdentity.ReadDirectory(backup));
        var destination = Path.Combine(output.Path, name);
        if (existing)
            File.WriteAllText(destination, "original");
        var transaction = new StepOutputChange(output, work, name);
        var before = BackUp(transaction, "export", existing ? ReadPinned(output, name) : null);
        if (staged)
        {
            File.WriteAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf), "exported");
            // The check before the publication refuses, as a changed session does.
            Assert.Throws<IOException>(() => transaction.Publish(before, static () => throw new IOException("changed")));
        }
        var identity = FileObjectIdentity.ReadDirectory(output.Path);
        var request = new WriteRecoveryRequest("export", new InstanceRef(1, DateTimeOffset.UnixEpoch), output.Path,
            new WriteFileIdentity(identity.Volume, identity.Low, identity.High), name);
        var asked = 0;

        var report = StepRestoreAct.Replay(request, data, static () => { }, () => asked++, static () => { },
            TestContext.Current.CancellationToken);

        Assert.Equal(0, asked);
        Assert.Equal("restored", report["stage"]!.GetValue<string>());
        Assert.True(report["nothingPublished"]!.GetValue<bool>());
        Assert.Equal(existing, File.Exists(destination));
    }

    // The worker died after renaming the new file into place and before recording it, and the file was then moved away: the
    // destination is empty again, but something was published.
    [Fact]
    public void A_recovery_whose_prepared_file_left_the_work_folder_does_not_say_nothing_was_published()
    {
        const string name = "part.step";
        var data = new DataRoot(_root.CreateSubdirectory("data").FullName);
        using var output = NewDirectory("output");
        var backup = Path.Combine(data.BackupsDir, "export");
        Directory.CreateDirectory(backup);
        using var work = OutputDirectory.Pin(backup, FileObjectIdentity.ReadDirectory(backup));
        var transaction = new StepOutputChange(output, work, name);
        var before = BackUp(transaction, "export", null);
        var prepared = Path.Combine(work.Path, StepOutputChange.StagedLeaf);
        File.WriteAllText(prepared, "exported");
        Assert.Throws<IOException>(() => transaction.Publish(before, static () => throw new IOException("changed")));
        File.Move(prepared, Path.Combine(_root.FullName, "moved-away.step"));
        var identity = FileObjectIdentity.ReadDirectory(output.Path);
        var request = new WriteRecoveryRequest("export", new InstanceRef(1, DateTimeOffset.UnixEpoch), output.Path,
            new WriteFileIdentity(identity.Volume, identity.Low, identity.High), name);
        var asked = 0;

        var report = StepRestoreAct.Replay(request, data, static () => { }, () => asked++, static () => { },
            TestContext.Current.CancellationToken);

        Assert.NotEqual(0, asked);
        Assert.Null(report["nothingPublished"]);
    }

    // Anything else at the destination is something to look into, with the ownership check as before.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_recovery_whose_destination_changed_still_asks_who_holds_the_folder(bool existing)
    {
        const string name = "part.step";
        var data = new DataRoot(_root.CreateSubdirectory("data").FullName);
        using var output = NewDirectory("output");
        var backup = Path.Combine(data.BackupsDir, "export");
        Directory.CreateDirectory(backup);
        using var work = OutputDirectory.Pin(backup, FileObjectIdentity.ReadDirectory(backup));
        var destination = Path.Combine(output.Path, name);
        if (existing)
            File.WriteAllText(destination, "original");
        var transaction = new StepOutputChange(output, work, name);
        _ = BackUp(transaction, "export", existing ? ReadPinned(output, name) : null);
        File.WriteAllText(destination, "someone else's");
        var identity = FileObjectIdentity.ReadDirectory(output.Path);
        var request = new WriteRecoveryRequest("export", new InstanceRef(1, DateTimeOffset.UnixEpoch), output.Path,
            new WriteFileIdentity(identity.Volume, identity.Low, identity.High), name);
        var asked = 0;

        var report = StepRestoreAct.Replay(request, data, static () => { }, () => asked++, static () => { },
            TestContext.Current.CancellationToken);

        Assert.NotEqual(0, asked);
        Assert.Equal("conflict", report["stage"]!.GetValue<string>());
        Assert.Null(report["nothingPublished"]);
        Assert.Equal("someone else's", File.ReadAllText(destination));
    }

    [Fact]
    public void A_repeated_recovery_of_a_file_another_program_is_writing_is_retryable()
    {
        const string name = "part.step";
        var data = new DataRoot(_root.CreateSubdirectory("data").FullName);
        using var output = NewDirectory("output");
        Directory.CreateDirectory(Path.Combine(data.BackupsDir, "export"));
        var backup = Path.Combine(data.BackupsDir, "export");
        using var work = OutputDirectory.Pin(backup, FileObjectIdentity.ReadDirectory(backup));
        var destination = Path.Combine(output.Path, name);
        File.WriteAllText(destination, "original");
        var transaction = new StepOutputChange(output, work, name);
        var before = BackUp(transaction, "export", ReadPinned(output, name));
        File.WriteAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf), "exported");
        transaction.Publish(before, static () => { });
        var identity = FileObjectIdentity.ReadDirectory(output.Path);
        var request = new WriteRecoveryRequest("export", new InstanceRef(1, DateTimeOffset.UnixEpoch), output.Path,
            new WriteFileIdentity(identity.Volume, identity.Low, identity.High), name);
        JsonObject Replay() => StepRestoreAct.Replay(request, data, static () => { }, static () => { }, static () => { },
            TestContext.Current.CancellationToken);
        Assert.Equal("restored", Replay()["stage"]!.GetValue<string>());

        using (new FileStream(destination, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            Assert.Equal("retryable", Replay()["stage"]!.GetValue<string>());

        Assert.Equal("restored", Replay()["stage"]!.GetValue<string>());
        Assert.Equal("original", File.ReadAllText(destination));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_repeated_recovery_reports_a_later_edit_as_a_conflict_and_leaves_it(bool existing)
    {
        using var output = NewDirectory("output");
        using var work = NewDirectory("work");
        const string name = "part.step";
        var destination = Path.Combine(output.Path, name);
        if (existing)
            File.WriteAllText(destination, "original");
        var initial = existing ? ReadPinned(output, name) : null;
        var transaction = new StepOutputChange(output, work, name);
        var before = BackUp(transaction, "export", initial);
        File.WriteAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf), "exported");
        transaction.Publish(before, static () => { });
        var restored = transaction.Recover(transaction.Read());
        Assert.Equal(OutputChangeStage.Restored, restored.Stage);
        File.WriteAllText(destination, "edited between two starts");

        var repeated = transaction.Recover(transaction.Read());

        Assert.Equal(OutputChangeStage.Conflict, repeated.Stage);
        Assert.Equal("edited between two starts", File.ReadAllText(destination));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interrupted_publication_recovers_an_owned_output_and_retains_backup(bool existing)
    {
        using var output = NewDirectory("output");
        using var work = NewDirectory("work");
        const string name = "part.step";
        var destination = Path.Combine(output.Path, name);
        if (existing)
            File.WriteAllText(destination, "original");
        var initial = existing ? ReadPinned(output, name) : null;
        var transaction = new StepOutputChange(output, work, name);
        var before = BackUp(transaction, "export", initial);
        File.WriteAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf), "exported");
        var published = transaction.Publish(before, static () => { });
        Assert.Equal(OutputChangeStage.Published, published.Stage);

        Assert.Throws<IOException>(() => transaction.Recover(transaction.Read(),
            () => throw new IOException("Ownership changed before the recovery move.")));
        Assert.Equal("exported", File.ReadAllText(destination));
        Assert.Equal(OutputChangeStage.RestorePending, transaction.Read().Stage);

        var recovered = transaction.Recover(transaction.Read());
        Assert.Equal(OutputChangeStage.Restored, recovered.Stage);
        Assert.Equal(recovered, transaction.Recover(recovered));
        if (existing)
            Assert.Equal("original", File.ReadAllText(destination));
        else
            Assert.False(File.Exists(destination));
        Assert.Equal("exported", File.ReadAllText(Path.Combine(work.Path, StepOutputChange.RecoveredLeaf)));
    }

    [Fact]
    public void Recovery_preserves_the_user_claim_and_unrelated_sibling()
    {
        using var output = NewDirectory("output");
        using var work = NewDirectory("work");
        const string name = "part.step";
        var destination = Path.Combine(output.Path, name);
        var sibling = Path.Combine(output.Path, "unrelated");
        File.WriteAllText(destination, "original");
        File.WriteAllText(sibling, "unrelated bytes");
        var transaction = new StepOutputChange(output, work, name);
        var before = BackUp(transaction, "export", ReadPinned(output, name));
        File.WriteAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf), "exported");
        _ = transaction.Publish(before, static () => { });
        var claimant = Path.Combine(output.Path, "claimant");
        File.WriteAllText(claimant, "user replacement");
        File.Move(claimant, destination, overwrite: true);

        var recovered = transaction.Recover(transaction.Read());
        Assert.Equal(OutputChangeStage.Conflict, recovered.Stage);
        Assert.Equal("user replacement", File.ReadAllText(destination));
        Assert.Equal("unrelated bytes", File.ReadAllText(sibling));
        Assert.Equal("original", File.ReadAllText(Path.Combine(work.Path, StepOutputChange.DisplacedLeaf)));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void Explicit_restore_backs_up_the_approved_later_contents(bool hadOriginal, bool editedAfterApproval, bool verified)
    {
        using var output = NewDirectory("output");
        using var export = NewDirectory("export");
        using var undo = NewDirectory("undo");
        using var undoneUndo = NewDirectory("undone-undo");
        const string name = "part.step";
        var destination = Path.Combine(output.Path, name);
        if (hadOriginal)
            File.WriteAllText(destination, "original");
        var original = hadOriginal ? ReadPinned(output, name) : null;
        var publication = new StepOutputChange(output, export, name);
        var published = BackUp(publication, "export", original);
        File.WriteAllText(Path.Combine(export.Path, StepOutputChange.StagedLeaf), "exported");
        published = publication.Publish(published, static () => { });
        if (verified)
            published = publication.Verify(published, static () => { });

        File.Delete(destination);
        File.WriteAllText(destination, "approved later file");
        var approved = ReadPinned(output, name);
        var restore = new StepOutputChange(output, undo, name);
        var staged = restore.StageRestore("undo", published, export, approved);
        if (editedAfterApproval)
        {
            File.WriteAllText(destination, "even later file");
            Assert.Throws<IOException>(() => restore.Publish(staged, static () => { }));
            Assert.Equal("even later file", File.ReadAllText(destination));
            return;
        }

        var restored = restore.Verify(restore.Publish(staged, static () => { }), static () => { });
        if (hadOriginal)
            Assert.Equal("original", File.ReadAllText(destination));
        else
            Assert.False(File.Exists(destination));
        var undoRestore = new StepOutputChange(output, undoneUndo, name);
        var again = undoRestore.StageRestore("undo-undo", restored, undo, restored.Staged);
        _ = undoRestore.Verify(undoRestore.Publish(again, static () => { }), static () => { });
        Assert.Equal("approved later file", File.ReadAllText(destination));
    }

    [Fact]
    public void Late_ownership_refusal_after_displacement_leaves_only_the_recoverable_original()
    {
        using var output = NewDirectory("output");
        using var work = NewDirectory("work");
        const string name = "part.step";
        var path = Path.Combine(output.Path, name);
        File.WriteAllText(path, "original");
        var transaction = new StepOutputChange(output, work, name);
        var before = BackUp(transaction, "export", ReadPinned(output, name));
        File.WriteAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf), "staged");

        Assert.Throws<IOException>(() => transaction.Publish(before,
            () =>
            {
                Assert.True(File.Exists(path));
                Assert.ThrowsAny<IOException>(() => File.WriteAllText(path, "late claimant"));
            }, () =>
            {
                Assert.False(File.Exists(path));
                Assert.Equal(OutputChangeStage.Displaced, transaction.Read().Stage);
                throw new IOException("Another process can now own a scoped document.");
            }));

        Assert.False(File.Exists(path));
        Assert.Equal("staged", File.ReadAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf)));
        Assert.Equal(OutputChangeStage.Restored, transaction.Recover(transaction.Read()).Stage);
        Assert.Equal("original", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Lost_publication_evidence_is_reported_even_when_output_rollback_succeeds(bool afterPublish, bool sessionChanged)
    {
        using var output = NewDirectory("output");
        using var work = NewDirectory("work");
        const string name = "part.step";
        const string source = "part.SLDPRT";
        const string model = "interactive.SLDPRT";
        var path = Path.Combine(output.Path, name);
        File.WriteAllText(path, "original");
        var transaction = new StepOutputChange(output, work, name);
        var before = BackUp(transaction, "export", ReadPinned(output, name));
        File.WriteAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf), "staged");
        var findings = new List<JobFinding>();
        var failure = sessionChanged
            ? new ClosedStepAct.SessionChangedException(model, "An open model changed during STEP publication.")
            : new IOException("Continuous observation of the approved source was lost.");

        StepOutputManifest? published = null;
        if (afterPublish)
            published = transaction.Publish(before, static () => { });
        var thrown = Record.Exception(() =>
        {
            if (published is not null)
                transaction.Verify(published, CheckEvidence);
            else
                transaction.Publish(before, static () => { }, CheckEvidence);
        });

        Assert.Same(failure, thrown);
        Assert.Equal(afterPublish ? OutputChangeStage.Published : OutputChangeStage.Displaced, transaction.Read().Stage);
        Assert.Contains(findings, finding => finding.Kind == "writeScopeUnreconciled" &&
            finding.Path == (sessionChanged ? model : source) && finding.Detail.Contains(failure.Message, StringComparison.Ordinal));
        Assert.Equal(OutputChangeStage.Restored, transaction.Recover(transaction.Read()).Stage);
        Assert.Equal("original", File.ReadAllText(path));
        if (afterPublish)
            Assert.Equal("staged", File.ReadAllText(Path.Combine(work.Path, StepOutputChange.RecoveredLeaf)));
        else
            Assert.Equal("staged", File.ReadAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf)));

        void CheckEvidence() => ClosedStepAct.RequirePublicationEvidence(source, () => throw failure, findings.Add);
    }

    [Fact]
    public void A_late_verification_failure_retains_the_publication_and_archived_files()
    {
        using var output = NewDirectory("output");
        using var work = NewDirectory("work");
        const string name = "part.step";
        var path = Path.Combine(output.Path, name);
        File.WriteAllText(path, "original");
        var transaction = new StepOutputChange(output, work, name);
        var before = BackUp(transaction, "export", ReadPinned(output, name));
        File.WriteAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf), "exported");
        var published = transaction.Publish(before, static () => { }, static () => { });
        Assert.Throws<IOException>(() => transaction.Verify(published,
            static () => throw new IOException("An unrelated interactive model changed.")));
        Assert.Equal(OutputChangeStage.Published, transaction.Read().Stage);
        Assert.Equal("exported", File.ReadAllText(path));
        Assert.Equal("original", File.ReadAllText(Path.Combine(work.Path, StepOutputChange.DisplacedLeaf)));
    }

    private static StepOutputManifest BackUp(StepOutputChange change, string id, OutputFileState? original) =>
        change.BackUp(id, "source", new(default, 1, "source-hash"), new(default, 1, "source-hash"), DateTime.UnixEpoch, original);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_changed_independently_checked_stage_cannot_displace_the_original(bool sameBytesNewIdentity)
    {
        using var output = NewDirectory("output");
        using var work = NewDirectory("work");
        const string leaf = "one.step";
        var destination = Path.Combine(output.Path, leaf);
        var staging = Path.Combine(work.Path, StepOutputChange.StagedLeaf);
        File.WriteAllText(destination, "original");
        File.WriteAllText(staging, "checked");
        var expected = ReadPinned(work, StepOutputChange.StagedLeaf);
        var change = new StepOutputChange(output, work, leaf);
        var backup = BackUp(change, "export", ReadPinned(output, leaf));
        if (sameBytesNewIdentity)
        {
            var replacement = Path.Combine(work.Path, "replacement.step");
            File.WriteAllText(replacement, "checked");
            File.Move(replacement, staging, overwrite: true);
        }
        else
            File.WriteAllText(staging, "changed");
        Assert.Throws<IOException>(() => change.Publish(backup, static () => { }, expectedStage: expected));
        Assert.Equal("original", File.ReadAllText(destination));
        Assert.Equal(OutputChangeStage.BackedUp, change.Read().Stage);
    }

    [Fact]
    public void Cancellation_during_publication_evidence_collection_is_not_a_scope_finding()
    {
        var findings = new List<JobFinding>();
        var cancellation = new OperationCanceledException();
        var thrown = Assert.Throws<OperationCanceledException>(() =>
            ClosedStepAct.RequirePublicationEvidence("(session)", () => throw cancellation, findings.Add));
        Assert.Same(cancellation, thrown);
        Assert.Empty(findings);
    }

    private OutputDirectory NewDirectory(string name)
    {
        var path = _root.CreateSubdirectory(name).FullName;
        return OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));
    }

    private static OutputFileState ReadPinned(OutputDirectory directory, string name)
    {
        using var file = directory.Open(name);
        return file.State;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
