using SwAgent.Bridge.Plugin;
using Xunit;

namespace SwAgent.Bridge.Tests.Plugin;

/// <summary>
/// The plugin folders' ownership and swap (SPEC/03 §13.1, §15), the cases tools/test-dev-install.ps1
/// checks for the dev install's <c>Install-Folder</c>: refusal of an unowned folder, the put-back when
/// the new folder cannot be renamed in (a file held open in it), nothing changed when the old one
/// cannot be renamed aside, and old copies.
/// </summary>
public sealed class PluginFoldersTests : IDisposable
{
    private static readonly TimeSpan FastRetry = TimeSpan.FromMilliseconds(1);

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void An_unowned_folder_is_refused_and_an_owned_or_missing_one_accepted()
    {
        var foreign = Folder("foreign", "theirs", owned: false);
        var owned = Folder("owned", "ours", owned: true);

        Assert.Throws<PluginFolderNotOwnedException>(() => PluginFolders.AssertOwnedOrMissing(foreign));
        Assert.Throws<PluginFolderNotOwnedException>(() => PluginFolders.CreateOwned(foreign));
        PluginFolders.AssertOwnedOrMissing(owned);
        PluginFolders.AssertOwnedOrMissing(Path.Combine(_temp.Path, "missing"));
        Assert.Equal("theirs", Content(foreign));

        PluginFolders.CreateOwned(owned);
        Assert.Equal([PluginFolders.MarkerFileName], Directory.GetFiles(owned).Select(Path.GetFileName));
    }

    [Fact]
    public void A_swap_refuses_an_unowned_target_and_changes_nothing()
    {
        var foreign = Folder("app", "theirs", owned: false);
        var staged = Folder("staged", "new", owned: true);

        Assert.Throws<PluginFolderNotOwnedException>(() => PluginFolders.Swap(staged, foreign, FastRetry));

        Assert.Equal("theirs", Content(foreign));
        Assert.Equal("new", Content(staged));
    }

    [Fact]
    public void A_first_swap_moves_the_folder_in_and_a_second_replaces_it()
    {
        var target = Path.Combine(_temp.Path, "app");

        PluginFolders.Swap(Folder("staged1", "v1", owned: true), target, FastRetry);
        Assert.Equal("v1", Content(target));
        PluginFolders.Swap(Folder("staged2", "v2", owned: true), target, FastRetry);

        Assert.Equal("v2", Content(target));
        Assert.Equal(["app"], Directory.GetDirectories(_temp.Path).Select(Path.GetFileName));
    }

    [Fact]
    public void When_the_new_folder_cannot_be_renamed_in_the_old_one_is_put_back()
    {
        var target = Path.Combine(_temp.Path, "app");
        PluginFolders.Swap(Folder("staged1", "v1", owned: true), target, FastRetry);
        var staged = Folder("staged2", "v2", owned: true);

        // A file held open with no sharing: its folder cannot be renamed until it is released.
        using (new FileStream(Path.Combine(staged, "content.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => PluginFolders.Swap(staged, target, FastRetry));

        Assert.Equal("v1", Content(target));
        Assert.True(PluginFolders.IsOwned(target));
        Assert.Equal("v2", Content(staged));
        Assert.Empty(Directory.GetDirectories(_temp.Path, "app.old-*"));

        // Released, the same swap succeeds.
        PluginFolders.Swap(staged, target, FastRetry);
        Assert.Equal("v2", Content(target));
        Assert.Empty(Directory.GetDirectories(_temp.Path, "app.old-*"));
    }

    [Fact]
    public void When_the_old_folder_cannot_be_renamed_aside_nothing_changes()
    {
        var target = Path.Combine(_temp.Path, "app");
        PluginFolders.Swap(Folder("staged1", "v1", owned: true), target, FastRetry);
        var staged = Folder("staged2", "v2", owned: true);

        using (new FileStream(Path.Combine(target, "content.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => PluginFolders.Swap(staged, target, FastRetry));

        Assert.Equal("v1", Content(target));
        Assert.Equal("v2", Content(staged));
        Assert.Empty(Directory.GetDirectories(_temp.Path, "app.old-*"));
    }

    [Fact]
    public async Task A_rename_held_briefly_succeeds_on_a_retry()
    {
        var target = Path.Combine(_temp.Path, "app");
        PluginFolders.Swap(Folder("staged1", "v1", owned: true), target, FastRetry);
        var staged = Folder("staged2", "v2", owned: true);
        var held = new FileStream(Path.Combine(staged, "content.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        // Released after about two of the ten 500 ms retries, as antivirus lets a fresh file go.
        var release = Task.Delay(TimeSpan.FromMilliseconds(800), TestContext.Current.CancellationToken).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);
        try
        {
            PluginFolders.Swap(staged, target);
        }
        finally
        {
            await release;
        }

        Assert.Equal("v2", Content(target));
    }

    [Fact]
    public void A_swap_deletes_owned_old_copies_only()
    {
        var target = Path.Combine(_temp.Path, "app");
        PluginFolders.Swap(Folder("staged1", "v1", owned: true), target, FastRetry);
        Folder("app.old-20000101000000000", "stale", owned: true);
        var foreign = Folder("app.old-foreign", "theirs", owned: false);

        PluginFolders.Swap(Folder("staged2", "v2", owned: true), target, FastRetry);

        Assert.Equal("v2", Content(target));
        Assert.Equal(["app.old-foreign"], Directory.GetDirectories(_temp.Path, "app.old-*").Select(Path.GetFileName));
        Assert.Equal("theirs", Content(foreign));
    }

    private string Folder(string name, string content, bool owned)
    {
        var path = Path.Combine(_temp.Path, name);
        if (owned)
            PluginFolders.CreateOwned(path);
        else
            Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "content.txt"), content);
        return path;
    }

    private static string Content(string folder)
    {
        var file = Path.Combine(folder, "content.txt");
        return File.Exists(file) ? File.ReadAllText(file) : "<missing>";
    }
}
