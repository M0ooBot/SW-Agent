using System.Text;
using Xunit;

namespace SwAgent.Core.Tests;

/// <summary>The temp-file-and-move write shared by <c>tools.json</c> and the start markers.</summary>
public sealed class AtomicFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "swagent-atomic-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void It_creates_the_folder_and_replaces_an_old_file_leaving_no_temp_file()
    {
        var path = Path.Combine(_root, "sub", "file.json");
        AtomicFile.Write(path, "old"u8);
        AtomicFile.Write(path, "new"u8);
        Assert.Equal("new", File.ReadAllText(path, Encoding.UTF8));
        Assert.Equal([path], Directory.GetFiles(Path.Combine(_root, "sub")));
    }

    [Fact]
    public void A_failed_move_throws_and_leaves_no_temp_file()
    {
        var path = Path.Combine(_root, "taken");
        Directory.CreateDirectory(path); // a folder where the file should go: the move fails
        var failure = Record.Exception(() => AtomicFile.Write(path, "x"u8));
        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString() ?? "it did not throw");
        Assert.Empty(Directory.GetFiles(_root));
    }
}
