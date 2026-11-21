using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class ClosedSplitFileSetTests : IDisposable
{
    private const string PublishId = "c_01M7X91056B448GF66X067ZEHN";
    private const string WithdrawId = "c_01M7X91056B448GF66X067ZEHP";
    private const string ReplayId = "c_01M7X91056B448GF66X067ZEHQ";
    private static readonly string Hash = new('a', 64);
    private static readonly string[] Configurations = ["Default", "Long"];
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("swagent-split-set-");

    [Fact]
    public void Both_files_round_trip_and_unrelated_siblings_stay_in_place()
    {
        using var stage = NewDirectory("stage");
        using var output = NewDirectory("output");
        using var published = NewDirectory(PublishId);
        var copies = Stage(stage);
        Publish(published, output, stage, copies, static _ => { });
        var first = new ClosedFileSetRecovery.Target(output.Path, output.Identity, copies[0].Leaf);
        var second = new ClosedFileSetRecovery.Target(output.Path, output.Identity, copies[1].Leaf);
        var original = new[] { (Target: first, State: Read(output, first)), (Target: second, State: Read(output, second)) };
        var sibling = Path.Combine(output.Path, "notes.txt");
        File.WriteAllText(sibling, "keep me");

        using var withdrawn = NewDirectory(WithdrawId);
        ClosedSplitFileSet.Restore(WithdrawId, Hash, withdrawn, published, PublishId, Hash, output,
            original.Select(item => (item.Target, Current: (OutputFileState?)item.State, Next: (OutputFileState?)null)).ToArray(),
            static _ => { }, CancellationToken.None);
        Assert.Null(output.Find(first.Leaf));
        Assert.Null(output.Find(second.Leaf));
        Assert.Equal("keep me", File.ReadAllText(sibling));

        using var replayed = NewDirectory(ReplayId);
        ClosedSplitFileSet.Restore(ReplayId, Hash, replayed, withdrawn, WithdrawId, Hash, output,
            original.Select(item => (item.Target, Current: (OutputFileState?)null, Next: (OutputFileState?)item.State)).ToArray(),
            static _ => { }, CancellationToken.None);
        foreach (var item in original)
        {
            var actual = Read(output, item.Target);
            Assert.Equal(item.State.Sha256, actual.Sha256);
            Assert.NotEqual(item.State.Identity, actual.Identity);
        }
        Assert.Equal("keep me", File.ReadAllText(sibling));
    }

    [Fact]
    public void Recovery_retires_only_the_proved_first_publication_when_the_second_path_is_claimed()
    {
        using var stage = NewDirectory("stage");
        using var output = NewDirectory("output");
        using var group = NewDirectory(PublishId);
        var copies = Stage(stage);
        var first = new ClosedFileSetRecovery.Target(output.Path, output.Identity, copies[0].Leaf);
        var second = new ClosedFileSetRecovery.Target(output.Path, output.Identity, copies[1].Leaf);
        Assert.Throws<System.ComponentModel.Win32Exception>(() => Publish(group, output, stage, copies, path =>
        {
            if (path == second.Path && output.Find(first.Leaf) is not null)
                File.WriteAllText(path, "later owner");
        }));
        Assert.NotNull(output.Find(first.Leaf));
        var restored = ClosedFileSetRecovery.Recover(group, PublishId, Hash, [first, second], static _ => { }, CancellationToken.None);
        Assert.Equal("conflict", restored["stage"]!.GetValue<string>());
        Assert.Equal("restored", restored["items"]![0]!["stage"]!.GetValue<string>());
        Assert.Equal("conflict", restored["items"]![1]!["stage"]!.GetValue<string>());
        Assert.Null(output.Find(first.Leaf));
        Assert.Equal("later owner", File.ReadAllText(second.Path));
    }

    [Fact]
    public void Interrupted_withdrawal_restores_the_first_file_and_keeps_a_later_edit_to_the_second()
    {
        using var stage = NewDirectory("stage");
        using var output = NewDirectory("output");
        using var publication = NewDirectory(PublishId);
        var copies = Stage(stage);
        Publish(publication, output, stage, copies, static _ => { });
        var first = new ClosedFileSetRecovery.Target(output.Path, output.Identity, copies[0].Leaf);
        var second = new ClosedFileSetRecovery.Target(output.Path, output.Identity, copies[1].Leaf);
        var before = new[] { Read(output, first), Read(output, second) };
        using var withdrawal = NewDirectory(WithdrawId);
        Assert.Throws<IOException>(() => ClosedSplitFileSet.Restore(WithdrawId, Hash, withdrawal, publication, PublishId, Hash, output,
            [(first, before[0], null), (second, before[1], null)], path =>
            {
                if (path == first.Path && withdrawal.Find(ClosedFileSetRecovery.ManifestLeaf) is not null)
                    File.WriteAllText(second.Path, "later edit to second");
            }, CancellationToken.None));

        Assert.Null(output.Find(first.Leaf));
        var recovered = ClosedFileSetRecovery.Recover(withdrawal, WithdrawId, Hash, [first, second], static _ => { }, CancellationToken.None);
        Assert.Equal("conflict", recovered["stage"]!.GetValue<string>());
        Assert.Equal(before[0], Read(output, first));
        Assert.Equal("later edit to second", File.ReadAllText(second.Path));
    }

    private static ClosedPartConfigurationSplit.Staged[] Stage(OutputDirectory stage) =>
        Configurations.Select(configuration =>
        {
            var leaf = configuration + ".step";
            File.WriteAllText(Path.Combine(stage.Path, leaf), configuration);
            using var file = stage.OpenForBackup(leaf);
            return new ClosedPartConfigurationSplit.Staged(configuration, leaf,
                new(StepOutputInventory.Wire(file.State.Identity), file.State.Length, file.State.Sha256), configuration);
        }).ToArray();

    private static void Publish(OutputDirectory group, OutputDirectory output, OutputDirectory stage,
        ClosedPartConfigurationSplit.Staged[] copies, Action<string> check)
    {
        var source = new FileFingerprint(default, 10, Hash);
        _ = ClosedSplitFileSet.Publish(PublishId, Hash, group, output, stage, copies, "source", source, source,
            DateTime.UnixEpoch, check, afterPublished: null, CancellationToken.None);
    }

    private static OutputFileState Read(OutputDirectory directory, ClosedFileSetRecovery.Target target)
    {
        using var file = directory.OpenForBackup(target.Leaf);
        return file.State;
    }

    private OutputDirectory NewDirectory(string name)
    {
        var path = _root.CreateSubdirectory(name).FullName;
        return OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
