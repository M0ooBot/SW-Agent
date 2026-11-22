using System.Text.Json.Nodes;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class ClosedFileSetRecoveryTests : IDisposable
{
    private const string Id = "c_01M7X91056B448GF66X067ZEHN";
    private static readonly string PlanHash = new('a', 64);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("swagent-file-set-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_resumed_set_rechecks_restored_items_and_finishes_the_other_path(bool laterEdit)
    {
        using var output = NewDirectory("output");
        var targets = Prepare(output, conflictingSecond: false);
        using (var group = OpenGroup())
            Assert.Throws<OperationCanceledException>(() => ClosedFileSetRecovery.Recover(group, Id, PlanHash, targets,
                target =>
                {
                    if (target == targets[1])
                        throw new OperationCanceledException();
                }, CancellationToken.None));
        Assert.Equal("original 0", File.ReadAllText(targets[0].Path));
        Assert.Equal("published 1", File.ReadAllText(targets[1].Path));
        if (laterEdit)
            File.WriteAllText(targets[0].Path, "later edit after first restore");

        using var resumed = OpenGroup();
        var report = ClosedFileSetRecovery.Recover(resumed, Id, PlanHash, targets, static _ => { }, CancellationToken.None);
        Assert.Equal(laterEdit ? "conflict" : "restored", report["stage"]!.GetValue<string>());
        Assert.Equal(laterEdit ? "later edit after first restore" : "original 0", File.ReadAllText(targets[0].Path));
        Assert.Equal("original 1", File.ReadAllText(targets[1].Path));
        var items = Assert.IsType<JsonArray>(report["items"]);
        Assert.Equal("restored", items[1]!["stage"]!.GetValue<string>());
        if (laterEdit)
            Assert.Equal("restored", items[0]!["priorStage"]!.GetValue<string>());
        var repeated = ClosedFileSetRecovery.Recover(resumed, Id, PlanHash, targets, static _ => { }, CancellationToken.None);
        Assert.True(JsonNode.DeepEquals(report, repeated));
    }

    [Fact]
    public void A_later_writer_on_one_path_does_not_stop_the_other_restore()
    {
        using var output = NewDirectory("output");
        var targets = Prepare(output, conflictingSecond: true);
        using var group = OpenGroup();
        var report = ClosedFileSetRecovery.Recover(group, Id, PlanHash, targets, static _ => { }, CancellationToken.None);
        Assert.Equal("conflict", report["stage"]!.GetValue<string>());
        Assert.Equal("original 0", File.ReadAllText(targets[0].Path));
        Assert.Equal("unrelated later replacement", File.ReadAllText(targets[1].Path));
        Assert.Equal("sibling", File.ReadAllText(Path.Combine(output.Path, "unrelated.txt")));
    }

    [Fact]
    public void The_last_recovery_comparison_detects_a_later_write_during_the_second_item()
    {
        using var output = NewDirectory("output");
        var targets = Prepare(output, conflictingSecond: false);
        using var group = OpenGroup();
        var edited = false;
        var report = ClosedFileSetRecovery.Recover(group, Id, PlanHash, targets, target =>
        {
            if (target != targets[1] || edited)
                return;
            Assert.Equal("original 0", File.ReadAllText(targets[0].Path));
            File.WriteAllText(targets[0].Path, "later writer during second restore");
            edited = true;
        }, CancellationToken.None);
        Assert.Equal("conflict", report["stage"]!.GetValue<string>());
        Assert.Equal("conflict", report["items"]![0]!["stage"]!.GetValue<string>());
        Assert.Equal("restored", report["items"]![0]!["priorStage"]!.GetValue<string>());
        Assert.Equal("restored", report["items"]![1]!["stage"]!.GetValue<string>());
        Assert.Equal("later writer during second restore", File.ReadAllText(targets[0].Path));
        Assert.Equal("original 1", File.ReadAllText(targets[1].Path));
    }

    private ClosedFileSetRecovery.Target[] Prepare(OutputDirectory output, bool conflictingSecond)
    {
        using var group = NewDirectory(Id);
        using var first = group.CreateChild(ClosedFileSetRecovery.BackupLeaf(0));
        using var second = group.CreateChild(ClosedFileSetRecovery.BackupLeaf(1));
        var targets = new[] { new ClosedFileSetRecovery.Target(output.Path, output.Identity, "first.step"),
            new ClosedFileSetRecovery.Target(output.Path, output.Identity, "second.step") };
        var firstItem = BackUp(targets[0], first, 0);
        var secondItem = BackUp(targets[1], second, 1);
        ClosedFileSetRecovery.Commit(group, Id, PlanHash, [new(targets[0], first.Identity), new(targets[1], second.Identity)]);
        _ = firstItem.Change.Publish(firstItem.Manifest, static () => { });
        _ = secondItem.Change.Publish(secondItem.Manifest, static () => { });
        File.WriteAllText(Path.Combine(output.Path, "unrelated.txt"), "sibling");
        if (conflictingSecond)
        {
            var replacement = Path.Combine(output.Path, "replacement.tmp");
            File.WriteAllText(replacement, "unrelated later replacement");
            File.Move(replacement, targets[1].Path, overwrite: true);
        }
        return targets;

        (StepOutputChange Change, StepOutputManifest Manifest) BackUp(ClosedFileSetRecovery.Target target,
            OutputDirectory work, int index)
        {
            File.WriteAllText(target.Path, $"original {index}");
            OutputFileState original;
            using (var file = output.OpenForBackup(target.Leaf))
                original = file.State;
            var change = new StepOutputChange(output, work, target.Leaf);
            var manifest = change.BackUp(Id, "source", new(default, 1, "source hash"), new(default, 1, "source hash"),
                DateTime.UnixEpoch, original);
            File.WriteAllText(Path.Combine(work.Path, StepOutputChange.StagedLeaf), $"published {index}");
            return (change, manifest);
        }
    }

    private OutputDirectory OpenGroup() => Pin(Path.Combine(_root.FullName, Id));

    private OutputDirectory NewDirectory(string name) => Pin(_root.CreateSubdirectory(name).FullName);

    private static OutputDirectory Pin(string path) => OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));

    public void Dispose() => _root.Delete(recursive: true);
}
