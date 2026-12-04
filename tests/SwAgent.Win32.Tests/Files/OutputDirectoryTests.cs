using System.ComponentModel;
using SwAgent.Win32.Files;
using Xunit;
using static SwAgent.Win32.Files.FileObservationNative;

namespace SwAgent.Win32.Tests.Files;

public sealed class OutputDirectoryTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("swagent-output-pin-");

    [Fact]
    public void Backup_rejects_named_streams_without_changing_either_stream()
    {
        var (_, output) = MakeDirectories();
        var file = Path.Combine(output, "destination");
        File.WriteAllText(file, "primary");
        File.WriteAllText(file + ":comment", "secondary");
        using var outputPin = Pin(output);
        Assert.Throws<IOException>(() => outputPin.Open("destination"));
        Assert.Equal("primary", File.ReadAllText(file));
        Assert.Equal("secondary", File.ReadAllText(file + ":comment"));
    }

    [Fact]
    public void A_bounded_read_uses_the_same_pinned_file_for_each_consumer()
    {
        var (work, _) = MakeDirectories();
        const string leaf = "evidence.json";
        var path = Path.Combine(work, leaf);
        File.WriteAllBytes(path, "[1,2]"u8.ToArray());
        using var directory = Pin(work);

        Assert.Throws<IOException>(() => directory.OpenForBackup(leaf, maximumLength: 4));
        using var evidence = directory.OpenForBackup(leaf, maximumLength: 5);
        Assert.ThrowsAny<IOException>(() => File.WriteAllText(path, "[3]"));
        var values = Assert.IsType<int[]>(evidence.Read(stream => System.Text.Json.JsonSerializer.Deserialize<int[]>(stream)));
        Assert.Equal([1, 2], values);
        Assert.Equal((int)'[', evidence.Read(stream => stream.ReadByte()));
    }

    [Fact]
    public void Exclusive_backup_of_pinned_source_must_precede_writable_reopen()
    {
        var (work, _) = MakeDirectories();
        const string leaf = "fixture.txt";
        var sourcePath = Path.Combine(work, leaf);
        File.WriteAllText(sourcePath, "saved baseline");
        using var sourceDir = Pin(work);
        using var sourcePin = sourceDir.PinAgainstReplacement(leaf, out var sourceIdentity);
        using (var writer = new FileStream(sourcePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var refused = Assert.Throws<Win32Exception>(() => sourceDir.OpenForBackup(leaf, maximumLength: 1024));
            Assert.Equal(32, refused.NativeErrorCode);
        }

        using var backups = sourceDir.CreateChild("turn-backup");
        var backupPath = Path.Combine(backups.Path, leaf);
        using (var closed = sourceDir.OpenForBackup(leaf, maximumLength: 1024))
        {
            Assert.Equal(sourceIdentity, closed.State.Identity);
            Assert.ThrowsAny<IOException>(() => File.OpenWrite(sourcePath));
            closed.CopyBackup(backupPath);
        }

        using var backup = backups.OpenForBackup(leaf, maximumLength: 1024);
        Assert.NotEqual(sourceIdentity, backup.State.Identity);
        var captured = new Dictionary<FileObjectIdentity, OutputDirectory.OutputFile> { [sourceIdentity] = backup };
        using var reopened = new FileStream(sourcePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Assert.ThrowsAny<IOException>(() => File.OpenWrite(backupPath));
        var liveIdentity = FileObjectIdentity.Read(sourcePath);
        Assert.Same(backup, captured[liveIdentity]);
        Assert.Equal(sourceIdentity, liveIdentity);
        Assert.Equal(sourceIdentity, sourceDir.Find(leaf));
        Assert.Equal(reopened.Length, backup.State.Length);
        Assert.Equal(backup.State, backup.ReadCurrentState());
        Assert.Equal("saved baseline", backup.Read(stream =>
        {
            using var reader = new StreamReader(stream, leaveOpen: true);
            return reader.ReadToEnd();
        }));
    }

    [Fact]
    public void Private_child_creation_is_exclusive_and_pins_the_directory()
    {
        var (work, _) = MakeDirectories();
        using var parent = Pin(work);
        using var child = parent.CreateChild("private");
        File.WriteAllText(Path.Combine(child.Path, "other-data"), "later contents");
        Assert.Throws<Win32Exception>(() => parent.CreateChild("private"));
        Assert.ThrowsAny<IOException>(() => Directory.Move(child.Path, Path.Combine(work, "displaced")));
        Assert.Equal("later contents", File.ReadAllText(Path.Combine(child.Path, "other-data")));
    }

    [Fact]
    public void Private_retirement_requires_the_exact_file_and_an_empty_owned_directory()
    {
        var (work, _) = MakeDirectories();
        using var parent = Pin(work);
        using var child = parent.CreateChild("private");
        var original = Path.Combine(child.Path, "native");
        var other = Path.Combine(child.Path, "other");
        File.WriteAllText(original, "staged");
        File.WriteAllText(other, "unexpected");
        var identity = FileObjectIdentity.Read(original);
        var otherIdentity = FileObjectIdentity.Read(other);

        Assert.Throws<IOException>(() => child.DeleteChildFile("native", otherIdentity));
        using (var held = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<Win32Exception>(() => child.DeleteChildFile("native", identity));
        child.DeleteChildFile("native", identity);
        Assert.False(File.Exists(original));

        child.Dispose();
        Assert.Throws<Win32Exception>(() => parent.DeleteEmptyChild("private", child.Identity));
        Assert.Equal("unexpected", File.ReadAllText(other));
        File.Delete(other);
        parent.DeleteEmptyChild("private", child.Identity);
        Assert.False(Directory.Exists(child.Path));
    }

    [Fact]
    public void Private_in_place_edit_preserves_file_identity_and_denies_replacement()
    {
        var (work, _) = MakeDirectories();
        var path = Path.Combine(work, "private");
        var replacement = Path.Combine(work, "replacement");
        File.WriteAllText(path, "original");
        File.WriteAllText(replacement, "competing file");
        using var directory = Pin(work);
        var identity = FileObjectIdentity.Read(path);
        Assert.Throws<IOException>(() => directory.PinForInPlaceEdit("private", FileObjectIdentity.Read(replacement)));
        using (directory.PinForInPlaceEdit("private", identity))
        {
            var blocked = Record.Exception(() => File.Move(replacement, path, overwrite: true));
            Assert.True(blocked is IOException or UnauthorizedAccessException, $"Expected a file-sharing refusal, got {blocked}.");
            File.WriteAllText(path, "edited in place");
            Assert.Equal(identity, directory.Find("private"));
        }
        Assert.Equal("edited in place", File.ReadAllText(path));
        Assert.Equal("competing file", File.ReadAllText(replacement));
    }

    [Fact]
    public void Publishing_a_new_leaf_moves_the_exact_staged_object()
    {
        var (work, output) = MakeDirectories();
        File.WriteAllText(Path.Combine(work, "staged"), "new contents");
        using var workPin = Pin(work);
        using var outputPin = Pin(output);
        Assert.Null(outputPin.Find("destination"));
        using (var staged = workPin.Open("staged"))
        {
            staged.MoveNoReplace(outputPin, "destination");
            Assert.Equal(staged.State.Identity, outputPin.Find("destination"));
            Assert.Null(workPin.Find("staged"));
        }
        Assert.Equal("new contents", File.ReadAllText(Path.Combine(output, "destination")));
    }

    [Fact]
    public void A_late_output_claim_wins_without_replacing_the_competing_contents()
    {
        var (work, output) = MakeDirectories();
        File.WriteAllText(Path.Combine(work, "staged"), "new contents");
        using var workPin = Pin(work);
        using var outputPin = Pin(output);
        Assert.Null(outputPin.Find("destination"));
        File.WriteAllText(Path.Combine(output, "destination"), "competing claimant");

        using (var staged = workPin.Open("staged"))
        {
            Assert.Throws<Win32Exception>(() => staged.MoveNoReplace(outputPin, "destination"));
            Assert.Equal(staged.State.Identity, workPin.Find("staged"));
        }
        Assert.Equal("competing claimant", File.ReadAllText(Path.Combine(output, "destination")));
    }

    [Fact]
    public void The_approved_original_can_be_displaced_published_and_restored_by_identity()
    {
        var (work, output) = MakeDirectories();
        var destination = Path.Combine(output, "destination");
        File.WriteAllText(destination, "original bytes");
        File.WriteAllText(Path.Combine(work, "staged"), "replacement bytes");
        using var workPin = Pin(work);
        using var outputPin = Pin(output);
        OutputFileState original;
        using (var occupied = outputPin.Open("destination"))
        {
            original = occupied.State;
            Assert.Equal(original, occupied.ReadCurrentState());
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(destination, "late writer"));
            Assert.ThrowsAny<IOException>(() => File.Move(destination, Path.Combine(output, "elsewhere")));
            occupied.MoveNoReplace(workPin, "original");
            Assert.Equal(original.Identity, workPin.Find("original"));
            Assert.Equal(original, occupied.ReadCurrentState());
        }
        using (var staged = workPin.Open("staged"))
            staged.MoveNoReplace(outputPin, "destination");
        Assert.Equal("replacement bytes", File.ReadAllText(destination));

        using (var replacement = outputPin.Open("destination"))
            replacement.MoveNoReplace(workPin, "undo-backup");
        using (var backup = workPin.Open("original"))
        {
            Assert.Equal(original, backup.State);
            backup.MoveNoReplace(outputPin, "destination");
            Assert.Equal(original, backup.ReadCurrentState());
        }
        Assert.Equal("original bytes", File.ReadAllText(destination));
        Assert.Equal("replacement bytes", File.ReadAllText(Path.Combine(work, "undo-backup")));
        Assert.Equal(original.Identity, outputPin.Find("destination"));
    }

    [Fact]
    public void Final_tree_read_releases_its_handle_before_the_approved_overwrite_pin()
    {
        var (work, output) = MakeDirectories();
        const string leaf = "destination.sldprt";
        File.WriteAllText(Path.Combine(output, leaf), "approved original");
        using var workPin = Pin(work);
        using var outputPin = Pin(output);

        using (var heldForMove = outputPin.Open(leaf))
        {
            var blocked = Assert.Throws<Win32Exception>(() => outputPin.OpenForBackup(leaf));
            Assert.Equal(32, blocked.NativeErrorCode);
        }

        OutputFileState approved;
        using (var beforePublication = outputPin.OpenForBackup(leaf))
            approved = beforePublication.State;
        using (var move = outputPin.Open(leaf))
        {
            Assert.Equal(approved, move.State);
            Assert.Equal(approved, move.ReadCurrentState());
            move.MoveNoReplace(workPin, "escrow.sldprt");
        }
        Assert.Null(outputPin.Find(leaf));
        Assert.Equal(approved.Identity, workPin.Find("escrow.sldprt"));
    }

    [Fact]
    public void Observed_backup_reads_a_live_native_file_whose_writer_handle_remains_open()
    {
        var (_, output) = MakeDirectories();
        const string leaf = "live.sldprt";
        var path = Path.Combine(output, leaf);
        File.WriteAllText(path, "live bytes");
        using var outputPin = Pin(output);
        using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        var blocked = Assert.Throws<Win32Exception>(() => outputPin.OpenForBackup(leaf));
        Assert.Equal(32, blocked.NativeErrorCode);

        using var observed = outputPin.OpenForObservedBackup(leaf);
        Assert.Equal(outputPin.Find(leaf), observed.State.Identity);
        Assert.Equal(observed.State, observed.ReadCurrentState());
    }

    [Fact]
    public void A_claim_after_displacement_preserves_both_the_claimant_and_original()
    {
        var (work, output) = MakeDirectories();
        var destination = Path.Combine(output, "destination");
        File.WriteAllText(destination, "original bytes");
        File.WriteAllText(Path.Combine(work, "staged"), "replacement bytes");
        using var workPin = Pin(work);
        using var outputPin = Pin(output);
        using (var occupied = outputPin.Open("destination"))
            occupied.MoveNoReplace(workPin, "original");
        File.WriteAllText(destination, "later claimant");

        using (var staged = workPin.Open("staged"))
            Assert.Throws<Win32Exception>(() => staged.MoveNoReplace(outputPin, "destination"));
        using (var backup = workPin.Open("original"))
            Assert.Throws<Win32Exception>(() => backup.MoveNoReplace(outputPin, "destination"));
        Assert.Equal("later claimant", File.ReadAllText(destination));
        Assert.Equal("original bytes", File.ReadAllText(Path.Combine(work, "original")));
    }

    [Fact]
    public void An_approved_directory_ancestor_cannot_be_renamed_during_publication()
    {
        var parent = _scratch.CreateSubdirectory("parent");
        var output = parent.CreateSubdirectory("output");
        var moved = Path.Combine(_scratch.FullName, "moved");
        using (var pinned = Pin(output.FullName))
        {
            Assert.ThrowsAny<IOException>(() => Directory.Move(parent.FullName, moved));
            pinned.RequireCurrent();
        }
        Directory.Move(parent.FullName, moved);
        Assert.True(Directory.Exists(Path.Combine(moved, "output")));
    }

    private (string Work, string Output) MakeDirectories() =>
        (_scratch.CreateSubdirectory("work").FullName, _scratch.CreateSubdirectory("output").FullName);

    private static OutputDirectory Pin(string path)
    {
        using var initial = PinOutputDirectory(path);
        return OutputDirectory.Pin(path, OutputIdentity(initial));
    }

    public void Dispose() => _scratch.Delete(recursive: true);
}
