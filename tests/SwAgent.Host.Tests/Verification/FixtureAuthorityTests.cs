#if DEBUG
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Verification;

public sealed class FixtureAuthorityTests
{
    [Theory]
    [InlineData("Save3")]
    [InlineData("QuitDoc")]
    public void Replaced_file_generation_or_model_refuses_before_mutation(string operation)
    {
        const string path = "disposable";
        var first = new FixtureGeneration(1, DateTimeOffset.UnixEpoch);
        var reused = first with { Started = first.Started.AddSeconds(1) };
        var created = new FileObjectIdentity(1, 2, 0);
        var replacement = new FileObjectIdentity(1, 3, 0);
        using var authority = new PreparedFixtureAuthority(first,
            new Dictionary<string, FileObjectIdentity> { [path] = created });
        authority.RecordOpen(first, path, 10, _ => created, _ => {});
        var invoked = new List<string>();
        string Mutate()
        {
            invoked.Add(operation);
            return operation;
        }

        Assert.Throws<InvalidOperationException>(() => authority.Act(reused, path, 10, _ => created, Mutate));
        Assert.Throws<InvalidOperationException>(() => authority.Act(first, path, 10, _ => replacement, Mutate));
        Assert.Throws<InvalidOperationException>(() => authority.Act(first, path, 20, _ => created, Mutate));
        Assert.Throws<IOException>(() => authority.Act(first, path, 10, _ => throw new IOException("Reparse point"), Mutate));
        Assert.Empty(invoked);
        Assert.Equal(operation, authority.Act(first, path, 10, _ => created, Mutate));
    }

    [Fact]
    public void An_authorized_save_that_replaces_the_file_does_not_transfer_undo_or_close_authority()
    {
        const string path = "disposable";
        var generation = new FixtureGeneration(1, DateTimeOffset.UnixEpoch);
        var current = new FileObjectIdentity(1, 2, 0);
        var replacement = new FileObjectIdentity(1, 3, 0);
        using var authority = new PreparedFixtureAuthority(generation,
            new Dictionary<string, FileObjectIdentity> { [path] = current });
        authority.RecordOpen(generation, path, 10, _ => current, _ => {});

        authority.Act(generation, path, 10, _ => current, () => current = replacement);

        var closedOrUndone = false;
        Assert.Throws<InvalidOperationException>(() =>
            authority.Act(generation, path, 10, _ => current, () => closedOrUndone = true));
        Assert.Throws<InvalidOperationException>(() =>
            authority.Act(generation, path, 20, _ => current, () => closedOrUndone = true));
        Assert.False(closedOrUndone);
    }

    [Fact]
    public void Replacing_an_ordinary_file_changes_its_native_identity()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentFixtureAuthority");
        try
        {
            var target = Path.Combine(folder.FullName, "fixture.txt");
            var replacement = Path.Combine(folder.FullName, "another.txt");
            File.WriteAllText(target, "fixture");
            File.WriteAllText(replacement, "fixture");
            var before = FileObjectIdentity.Read(target);

            var generation = new FixtureGeneration(1, DateTimeOffset.UnixEpoch);
            using var authority = new PreparedFixtureAuthority(generation,
                new Dictionary<string, FileObjectIdentity> { [target] = before });
            authority.RecordOpen(generation, target, 10, FileObjectIdentity.Read, _ => {});
            File.Move(replacement, target, overwrite: true);

            Assert.NotEqual(before, FileObjectIdentity.Read(target));
            var mutationInvoked = false;
            Assert.Throws<InvalidOperationException>(() =>
                authority.Act(generation, target, 10, FileObjectIdentity.Read, () => mutationInvoked = true));
            Assert.False(mutationInvoked);
        }
        finally { folder.Delete(recursive: true); }
    }
    [Fact]
    public void A_link_to_the_original_file_is_refused_before_identity_read()
    {
        var folder = Directory.CreateTempSubdirectory("SwAgentFixtureLink");
        try
        {
            var target = Path.Combine(folder.FullName, "fixture.txt");
            var link = Path.Combine(folder.FullName, "link.txt");
            File.WriteAllText(target, "fixture");
            try { File.CreateSymbolicLink(link, target); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Assert.Skip("This account cannot create a disposable symlink.");
            }

            Assert.Throws<System.ComponentModel.Win32Exception>(() => FileObjectIdentity.Read(link));
        }
        finally { folder.Delete(recursive: true); }
    }
}
#endif
