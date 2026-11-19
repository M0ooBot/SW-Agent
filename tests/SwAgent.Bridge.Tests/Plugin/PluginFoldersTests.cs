using SwAgent.Bridge.Plugin;
using Xunit;

namespace SwAgent.Bridge.Tests.Plugin;

/// <summary>
/// The plugin folders' ownership and the file and folder operations of a generation (SPEC/03 §13.1,
/// §15): taking over only a missing or empty side, replacing a file whole or not at all (retried while
/// a reader holds it), and removing a folder only when nothing holds a handle in it, so a failed delete
/// never leaves a half folder in use.
/// </summary>
public sealed class PluginFoldersTests : IDisposable
{
    private static readonly TimeSpan FastRetry = TimeSpan.FromMilliseconds(1);

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_missing_or_empty_folder_is_taken_over_and_one_with_content_or_a_file_refused()
    {
        var missing = Path.Combine(_temp.Path, "missing");
        var empty = Directory.CreateDirectory(Path.Combine(_temp.Path, "empty")).FullName;
        var foreign = Directory.CreateDirectory(Path.Combine(_temp.Path, "foreign")).FullName;
        File.WriteAllText(Path.Combine(foreign, "theirs.txt"), "theirs");
        var file = Path.Combine(_temp.Path, "file");
        File.WriteAllText(file, "a file");

        PluginFolders.EnsureOwned(missing);
        PluginFolders.EnsureOwned(empty);
        PluginFolders.EnsureOwned(missing);

        Assert.Equal([PluginFolders.MarkerFileName], Directory.EnumerateFileSystemEntries(missing).Select(Path.GetFileName));
        Assert.Equal([PluginFolders.MarkerFileName], Directory.EnumerateFileSystemEntries(empty).Select(Path.GetFileName));
        Assert.Throws<PluginFolderNotOwnedException>(() => PluginFolders.EnsureOwned(foreign));
        Assert.Throws<PluginFolderNotOwnedException>(() => PluginFolders.EnsureOwned(file));
        Assert.Equal(["theirs.txt"], Directory.EnumerateFileSystemEntries(foreign).Select(Path.GetFileName));
        Assert.Equal("a file", File.ReadAllText(file));
    }

    [Fact]
    public void A_file_is_replaced_whole_and_a_held_one_is_left_as_it_was()
    {
        var path = Path.Combine(_temp.Path, "marketplace.json");
        PluginFolders.ReplaceFile(path, "one\r\n", FastRetry);
        Assert.Equal("one\n", File.ReadAllText(path));

        // Read without delete sharing, as a reader may: the replace is refused until it lets go.
        Exception? refused;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            refused = Record.Exception(() => PluginFolders.ReplaceFile(path, "two\n", FastRetry));

        Assert.True(refused is IOException or UnauthorizedAccessException, refused?.ToString());

        Assert.Equal("one\n", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".new"));
        PluginFolders.ReplaceFile(path, "two\n", FastRetry);
        Assert.Equal("two\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task A_replace_held_briefly_succeeds_on_a_retry()
    {
        var path = Path.Combine(_temp.Path, "marketplace.json");
        PluginFolders.ReplaceFile(path, "one\n", FastRetry);
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        // Released after about two of the ten 500 ms retries, as antivirus lets a fresh file go.
        var release = Task.Delay(TimeSpan.FromMilliseconds(800), TestContext.Current.CancellationToken).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);
        try
        {
            PluginFolders.ReplaceFile(path, "two\n", PluginFolders.RetryDelay);
        }
        finally
        {
            await release;
        }

        Assert.Equal("two\n", File.ReadAllText(path));
    }

    [Fact]
    public void A_folder_in_use_is_not_removed_and_stays_whole()
    {
        var folder = Folder("sw-agent-1");
        var held = Path.Combine(folder, "skills", "SKILL.md");

        // Even a handle that allows delete keeps the folder from being renamed out of the way.
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            Assert.False(PluginFolders.TryRemove(folder));

        Assert.True(File.Exists(held));
        Assert.True(File.Exists(Path.Combine(folder, "other.txt")));
        Assert.Empty(Directory.GetDirectories(_temp.Path, "*.deleting"));

        Assert.True(PluginFolders.TryRemove(folder));
        Assert.False(Directory.Exists(folder));
        Assert.Empty(Directory.GetDirectories(_temp.Path));
        Assert.True(PluginFolders.TryRemove(folder));
    }

    [Fact]
    public void Unfinished_deletes_are_swept()
    {
        Folder("sw-agent-2.deleting");
        Folder("sw-agent-3.2.deleting");
        var kept = Folder("sw-agent-4");

        PluginFolders.SweepDeleting(_temp.Path);

        Assert.Equal([kept], Directory.GetDirectories(_temp.Path));
    }

    [Fact]
    public void An_owned_folder_is_deleted_marker_last_and_keeps_its_marker_when_something_is_held()
    {
        var owned = Folder("windows.staging");
        File.WriteAllText(Path.Combine(owned, PluginFolders.MarkerFileName), PluginFolders.MarkerText);
        var foreign = Folder("windows.old-foreign");

        using (new FileStream(Path.Combine(owned, "skills", "SKILL.md"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(PluginFolders.TryDeleteOwned(owned));
        Assert.True(PluginFolders.IsOwned(owned));

        Assert.False(PluginFolders.TryDeleteOwned(foreign));
        Assert.True(File.Exists(Path.Combine(foreign, "other.txt")));
        Assert.True(PluginFolders.TryDeleteOwned(owned));
        Assert.False(Directory.Exists(owned));
    }

    private string Folder(string name)
    {
        var path = Path.Combine(_temp.Path, name);
        Directory.CreateDirectory(Path.Combine(path, "skills"));
        File.WriteAllText(Path.Combine(path, "skills", "SKILL.md"), "skill");
        File.WriteAllText(Path.Combine(path, "other.txt"), "other");
        return path;
    }
}
