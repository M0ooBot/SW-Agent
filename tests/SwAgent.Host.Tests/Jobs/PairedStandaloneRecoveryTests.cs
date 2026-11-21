using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class PairedStandaloneRecoveryTests
{
    [Fact]
    public void Compensates_an_applied_member_and_preserves_a_newer_sibling()
    {
        var backup = Fixture();
        var original = backup.Parts.Select(Original).ToArray();
        var actual = backup.Parts.Select(Expected).ToArray();
        var newer = actual[1] with { Model = State(.028, dirty: true, 'F') };
        actual[1] = newer;
        var changed = new List<int>();
        var phases = new List<string>();
        var result = PairedStandaloneRestore.Compensate(backup, 2, new IOException("the second leg was interrupted"),
            _ => actual.ToArray(), (index, before, target, _) =>
            {
                Assert.Equal(before, actual[index]);
                changed.Add(index);
                actual[index] = before with { Model = target };
            }, phases.Add, CancellationToken.None);

        Assert.False(result.Compensated);
        Assert.Equal([0], changed);
        Assert.Equal(["the second leg was interrupted"], phases);
        Assert.Equal(original[0], result.Items[0].After);
        Assert.Equal(newer, result.Items[1].After);
        Assert.Contains("unrecognized", result.Items[1].Problem);
    }

    [Fact]
    public void Reports_complete_compensation_only_when_both_originals_verify()
    {
        var backup = Fixture();
        var initial = backup.Parts.Select(Original).ToArray();
        var actual = new[] { Expected(backup.Parts[0]), initial[1] };
        var result = PairedStandaloneRestore.Compensate(backup, 1, new IOException("injected after the first leg"),
            _ => actual.ToArray(), (index, before, target, _) =>
            {
                Assert.Equal(0, index);
                Assert.Equal(before, actual[index]);
                Assert.Equal(initial[index].Model, target);
                actual[index] = before with { Model = target };
            }, _ => { }, CancellationToken.None);

        Assert.True(result.Compensated);
        Assert.Equal(initial, result.Items.Select(item => item.After));
    }

    [Fact]
    public void Does_not_reload_a_member_with_matching_semantics_but_an_unverified_body()
    {
        var backup = Fixture();
        var divergent = Expected(backup.Parts[0]) with { BodyVerified = false };
        var sibling = Original(backup.Parts[1]);
        var result = PairedStandaloneRestore.Compensate(backup, 1, new IOException("body mismatch"),
            _ => [divergent, sibling], (_, _, _, _) => throw new InvalidOperationException("Unexpected native reload."),
            _ => { }, CancellationToken.None);

        Assert.False(result.Compensated);
        Assert.Equal(divergent, result.Items[0].After);
        Assert.Contains("unrecognized", result.Items[0].Problem);
        Assert.Equal(sibling, result.Items[1].After);
    }

    [Fact]
    public void Fresh_first_member_recovery_and_its_inverse_never_reload_the_unchanged_sibling()
    {
        var original = Fixture();
        var beforeRecovery = original.Parts.Select(Original).ToArray();
        beforeRecovery[0] = Expected(original.Parts[0]);
        var recovery = original with
        {
            Parts = original.Parts.Select((part, index) => part with
            {
                LiveModel = beforeRecovery[index].Model,
                ExpectedResult = part.LiveModel,
            }).ToArray(),
        };
        var scope = new PairedStandaloneScope(original.Instance, new(
            new(original.Parts[0].Path, original.Parts[0].Dimension, .022),
            new(original.Parts[1].Path, original.Parts[1].Dimension, .023)), InterruptedFirstMember: true);
        var actual = beforeRecovery.ToArray();
        var changes = new List<int>();
        var restored = PairedStandaloneRestore.Run(scope, recovery, original, _ => actual.ToArray(), Reload,
            _ => { }, CancellationToken.None, CancellationToken.None);
        Assert.True(restored.Restored);
        Assert.Equal(original.Parts.Select(Original).ToArray(), actual);

        var inverse = original with
        {
            Parts = original.Parts.Select((part, index) => part with { ExpectedResult = beforeRecovery[index].Model }).ToArray(),
        };
        var replayed = PairedStandaloneRestore.Run(scope with { InterruptedFirstMember = null }, inverse, recovery,
            _ => actual.ToArray(), Reload, _ => { }, CancellationToken.None, CancellationToken.None);
        Assert.True(replayed.Restored);
        Assert.Equal(beforeRecovery, actual);
        Assert.Equal([0, 0], changes);

        void Reload(int member, PairedStandaloneRestore.Observed before, PairedStandaloneModelState target, CancellationToken _)
        {
            Assert.Equal(before, actual[member]);
            changes.Add(member);
            actual[member] = before with { Model = target };
        }
    }

    private static PairedStandaloneBackup Fixture()
    {
        var first = State(.020, false, 'A');
        var second = State(.020, false, 'B');
        return new("c_01M7Y8AA3Y6ASY1TV5N3MY9Y68", new string('A', 64), new(42, DateTimeOffset.UnixEpoch),
            new(1, 10, 0),
            [
                new("first", "D1@Boss-Extrude1", FileState(1), FileState(2), FileState(3), first, first, State(.022, true, 'C')),
                new("second", "D1@Boss-Extrude1", FileState(4), FileState(5), FileState(6), second, second, State(.023, true, 'D')),
            ]);
    }

    private static WriteFileState FileState(ulong id) => new(new(1, id, 0), 100, new string('A', 64));

    private static PairedStandaloneModelState State(double metres, bool dirty, char fill) =>
        new(new string(fill, 64), metres, dirty);

    private static PairedStandaloneRestore.Observed Original(PairedStandaloneArchive part) => new(part.Disk, part.LiveModel);

    private static PairedStandaloneRestore.Observed Expected(PairedStandaloneArchive part) => new(part.Disk, part.ExpectedResult!);
}
