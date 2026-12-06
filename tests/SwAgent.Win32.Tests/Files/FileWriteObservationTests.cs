using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Win32.Tests.Files;

public sealed partial class FileWriteObservationTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private readonly string _directory = Directory.CreateTempSubdirectory("SwAgentFileObserver").FullName;

    [Fact]
    public void Stable_files_are_covered_and_the_observer_does_not_hold_them_after_disposal()
    {
        var path = NewFile("model.txt");
        using (var observation = Arm(path))
        {
            observation.CaptureBaseline(TestContext.Current.CancellationToken);
            using var writer = OpenWriter(path);
            Assert.Empty(observation.Verify(TestContext.Current.CancellationToken));
        }

        var replacement = NewFile("replacement.txt", "BBBB");
        MoveReplace(replacement, path);
        Assert.Equal("BBBB", File.ReadAllText(path));
    }

#if DEBUG
    [Fact]
    public void Pinned_fixture_group_accepts_read_reopens_and_does_not_allow_writers()
    {
        var first = NewFile("first.txt");
        var second = NewFile("second.txt", "BBBB");
        var cancel = TestContext.Current.CancellationToken;
        using var directory = OutputDirectory.Pin(_directory, FileObjectIdentity.ReadDirectory(_directory));
        using var firstPin = directory.OpenForBackup("first.txt");
        using var secondPin = directory.OpenForBackup("second.txt");
        using var observation = FileWriteObservation.ArmForPinnedFixtureReopen([first, second], cancel);
        observation.CaptureBaseline(cancel);

        Assert.Equal("AAAA", File.ReadAllText(first));
        Assert.Equal("BBBB", File.ReadAllText(second));
        using (var read = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            Assert.Equal(65, read.ReadByte());
        Assert.Throws<IOException>(() => { using var writer = OpenWriter(first); });
        Assert.Throws<IOException>(() => { using var writer = OpenWriter(second); });
        Assert.Equal(firstPin.State, firstPin.ReadCurrentState());
        Assert.Equal(secondPin.State, secondPin.ReadCurrentState());
        Assert.Empty(observation.Verify(cancel));
    }

    [Fact]
    public void Pinned_fixture_handoff_overlaps_both_read_handle_observers_across_a_writable_reopen()
    {
        var path = NewFile("fixture.txt");
        var protectedPart = NewFile("part.txt");
        var cancel = TestContext.Current.CancellationToken;
        using var directory = OutputDirectory.Pin(_directory, FileObjectIdentity.ReadDirectory(_directory));
        using var pin = directory.PinAgainstReplacement("fixture.txt", out var identity);
        using var original = Arm(path);
        original.CaptureBaseline(cancel);
        using var parts = Arm(protectedPart);
        parts.CaptureBaseline(cancel);

        using var transition = FileWriteObservation.ArmForPinnedFixtureReopen(path, cancel);
        transition.CaptureBaseline(cancel);
        Assert.Empty(original.Verify(cancel));
        original.Dispose();
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Equal(4L, writer.Length);
            Assert.Equal(65, writer.ReadByte());
            using var rearmed = Arm(path);
            rearmed.CaptureBaseline(cancel);
            Assert.Equal(identity, directory.Find("fixture.txt"));
            Assert.Empty(parts.Verify(cancel));
            Assert.Empty(transition.Verify(cancel));
            transition.Dispose();

            WriteAndRevert(writer);
            Assert.Contains(rearmed.Verify(cancel), finding => finding.Kind == FileObservationFindingKind.OplockBroken);
            Assert.Empty(parts.Verify(cancel));
        }
        Assert.Equal("AAAA", File.ReadAllText(path));
    }

    [Fact]
    public void Pinned_fixture_handoff_reports_write_and_revert_without_sensitive_metadata()
    {
        var path = NewFile("fixture.txt");
        var cancel = TestContext.Current.CancellationToken;
        using var directory = OutputDirectory.Pin(_directory, FileObjectIdentity.ReadDirectory(_directory));
        using var pin = directory.PinAgainstReplacement("fixture.txt", out var identity);
        using var writer = OpenWriter(path);
        long unchanged = -1;
        Assert.True(SetFileTime(writer.SafeFileHandle, 0, 0, ref unchanged));
        WriteAndRevert(writer);
        var timestamp = File.GetLastWriteTimeUtc(path);

        using var original = Arm(path);
        original.CaptureBaseline(cancel);
        using var transition = FileWriteObservation.ArmForPinnedFixtureReopen(path, cancel);
        transition.CaptureBaseline(cancel);
        Assert.Empty(original.Verify(cancel));
        original.Dispose();

        WriteAndRevert(writer);

        Assert.Equal(identity, directory.Find("fixture.txt"));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));
        Assert.Contains(transition.Verify(cancel), finding => finding.Kind == FileObservationFindingKind.OplockBroken);
        writer.Dispose();
        Assert.Equal("AAAA", File.ReadAllText(path));
    }
#endif

    [Fact]
    public void Directory_observation_allows_enumeration_without_a_break()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_directory, "nested")).FullName;
        var path = Path.Combine(nested, "keep.txt");
        File.WriteAllText(path, "test");
        Assert.Equal(path, Assert.Single(Directory.GetFiles(nested)));
        Assert.Equal(nested, Assert.Single(Directory.GetDirectories(_directory)));
        var token = TestContext.Current.CancellationToken;
        using var observation = FileWriteObservation.ArmDirectories([nested, _directory], token);
        observation.CaptureBaseline(token);

        Assert.Equal(path, Assert.Single(Directory.GetFiles(nested)));
        Assert.Empty(observation.Verify(token));
    }

    [Fact]
    public void Directory_observation_detects_transient_child_with_restored_timestamp()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_directory, "nested")).FullName;
        var path = Path.Combine(nested, "transient.txt");
        var token = TestContext.Current.CancellationToken;
        using var observation = FileWriteObservation.ArmDirectories([nested, _directory], token);
        observation.CaptureBaseline(token);
        var before = Directory.GetLastWriteTimeUtc(nested);

        File.WriteAllText(path, "test");
        File.Delete(path);
        Directory.SetLastWriteTimeUtc(nested, before);

        Assert.Empty(Directory.EnumerateFileSystemEntries(nested));
        Assert.Equal(before, Directory.GetLastWriteTimeUtc(nested));
        Assert.Contains(observation.Verify(token), finding =>
            finding.Path == nested && finding.Kind == FileObservationFindingKind.OplockBroken);
    }

    [Fact]
    public void A_post_save_tree_baseline_detects_transient_file_and_namespace_changes()
    {
        var path = NewFile("selected.txt");
        var token = TestContext.Current.CancellationToken;
        using var writer = OpenWriter(path);
        long unchanged = -1;
        Assert.True(SetFileTime(writer.SafeFileHandle, 0, 0, ref unchanged));
        WriteAndRevert(writer);
        using var observation = FileWriteObservation.ArmTree([path], [_directory], token);
        observation.CaptureBaseline(token);

        WriteAndRevert(writer);
        var transient = NewFile("transient.txt");
        File.Delete(transient);
        var findings = observation.Verify(token);

        Assert.Contains(findings, finding => finding.Path == path && finding.Kind == FileObservationFindingKind.OplockBroken);
        Assert.Contains(findings, finding => finding.Path == _directory && finding.Kind == FileObservationFindingKind.OplockBroken);
    }

    [Fact]
    public void Write_and_revert_is_seen_at_verify_with_the_original_writer_still_open()
    {
        var path = NewFile("model.txt");
        using var writer = OpenWriter(path);
        long unchanged = -1;
        Assert.True(SetFileTime(writer.SafeFileHandle, 0, 0, ref unchanged));
        WriteAndRevert(writer);
        var timestamp = File.GetLastWriteTimeUtc(path);

        using var observation = Arm(path);
        observation.CaptureBaseline(TestContext.Current.CancellationToken);
        WriteAndRevert(writer);

        var finding = Assert.Single(observation.Verify(TestContext.Current.CancellationToken));
        Assert.Equal(FileObservationFindingKind.OplockBroken, finding.Kind);
        Assert.Equal(path, finding.Path);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete));
        Assert.Equal("AAAA", reader.ReadToEnd());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Metadata_pass_fence_catches_completed_write_before_consumer_dequeues(bool baselinePass)
    {
        var path = NewFile("model.txt");
        using var writer = OpenWriter(path);
        long unchanged = -1;
        Assert.True(SetFileTime(writer.SafeFileHandle, 0, 0, ref unchanged));
        WriteAndRevert(writer);

        var token = TestContext.Current.CancellationToken;
        using var pause = new ConsumerPause();
        FileOplockPort? port = null;
        using var observation = FileWriteObservation.Arm([path], () => port = pause.CreatePort(), token);
        var timestamp = File.GetLastWriteTimeUtc(path);
        Task? verify = null;
        try
        {
            if (baselinePass)
                port!.Fence(token);
            else
                observation.CaptureBaseline(token);
            Assert.True(pause.Parked.Wait(Deadline, token));

            WriteAndRevert(writer);
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));
            verify = Task.Run(() =>
            {
                if (baselinePass)
                {
                    var unavailable = Assert.Throws<FileObservationUnavailableException>(() => observation.CaptureBaseline(token));
                    Assert.Equal(path, unavailable.Path);
                }
                else
                {
                    var finding = Assert.Single(observation.Verify(token));
                    Assert.Equal(FileObservationFindingKind.OplockBroken, finding.Kind);
                    Assert.Equal(path, finding.Path);
                }
            }, token);
            Assert.True(pause.SecondFenceQueued.Wait(Deadline, token));
            Assert.False(verify.IsCompleted);
        }
        finally
        {
            pause.Resume.Set();
            if (verify is not null)
                await verify.WaitAsync(Deadline, token);
        }
    }

    [Fact]
    public async Task Lost_completion_port_releases_fence_and_drains_queued_and_pending_requests()
    {
        var broken = NewFile("broken.txt");
        var pending = NewFile("pending.txt");
        using var writer = OpenWriter(broken);
        long unchanged = -1;
        Assert.True(SetFileTime(writer.SafeFileHandle, 0, 0, ref unchanged));
        WriteAndRevert(writer);

        var token = TestContext.Current.CancellationToken;
        using var pause = new ConsumerPause(failOnResume: true);
        var observation = FileWriteObservation.Arm([broken, pending], pause.CreatePort, token);
        Task<IReadOnlyList<FileObservationFinding>>? verify = null;
        try
        {
            observation.CaptureBaseline(token);
            Assert.True(pause.Parked.Wait(Deadline, token));
            WriteAndRevert(writer);
            verify = Task.Run(() => observation.Verify(token), token);
            Assert.True(pause.SecondFenceQueued.Wait(Deadline, token));
        }
        finally
        {
            pause.Resume.Set();
            try
            {
                if (verify is not null)
                {
                    var findings = await verify.WaitAsync(Deadline, token);
                    Assert.Equal(2, findings.Count);
                    Assert.All(findings, finding => Assert.Equal(FileObservationFindingKind.CoverageLost, finding.Kind));
                }
            }
            finally
            {
                await Task.Run(observation.Dispose, CancellationToken.None).WaitAsync(Deadline, token);
            }
        }

        writer.Dispose();
        MoveReplace(NewFile("replacement.txt"), broken);
        MoveReplace(NewFile("another.txt"), pending);
    }

    private sealed class ConsumerPause(bool failOnResume = false) : IDisposable
    {
        private int _dequeues;
        private int _fences;

        internal ManualResetEventSlim Parked { get; } = new();
        internal ManualResetEventSlim Resume { get; } = new();
        internal ManualResetEventSlim SecondFenceQueued { get; } = new();

        internal FileOplockPort CreatePort() => new(
            beforeDequeue: () =>
            {
                if (Interlocked.Increment(ref _dequeues) != 2)
                    return true;
                Parked.Set();
                return Resume.Wait(Deadline) && !failOnResume;
            },
            fenceQueued: () =>
            {
                if (Interlocked.Increment(ref _fences) == 2)
                    SecondFenceQueued.Set();
            });

        public void Dispose()
        {
            Parked.Dispose();
            Resume.Dispose();
            SecondFenceQueued.Dispose();
        }
    }

    [Fact]
    public void Equal_length_write_with_restored_timestamp_invalidates_verification()
    {
        var path = NewFile("model.txt");
        var timestamp = File.GetLastWriteTimeUtc(path);
        using var observation = Arm(path);
        observation.CaptureBaseline(TestContext.Current.CancellationToken);

        File.WriteAllText(path, "BBBB");
        File.SetLastWriteTimeUtc(path, timestamp);

        var finding = Assert.Single(observation.Verify(TestContext.Current.CancellationToken));
        Assert.Equal(FileObservationFindingKind.OplockBroken, finding.Kind);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transient_rename_of_the_path_or_its_parent_invalidates_verification(bool ancestor)
    {
        var path = NewFile("model.txt");
        using var observation = Arm(path);
        observation.CaptureBaseline(TestContext.Current.CancellationToken);

        if (ancestor)
        {
            var renamed = _directory + ".renamed";
            Directory.Move(_directory, renamed);
            Directory.Move(renamed, _directory);
        }
        else
        {
            var renamed = path + ".renamed";
            File.Move(path, renamed);
            File.Move(renamed, path);
        }

        Assert.Contains(observation.Verify(TestContext.Current.CancellationToken),
            finding => finding.Path == path && finding.Kind == FileObservationFindingKind.OplockBroken);
    }

    [Fact]
    public void Replaced_file_supplies_both_identity_and_coverage_findings()
    {
        var path = NewFile("model.txt");
        var replacement = NewFile("replacement.txt");
        using var observation = Arm(path);
        observation.CaptureBaseline(TestContext.Current.CancellationToken);

        MoveReplace(replacement, path);

        var findings = observation.Verify(TestContext.Current.CancellationToken);
        Assert.Contains(findings, finding => finding.Path == path && finding.Kind == FileObservationFindingKind.OplockBroken);
        Assert.Contains(findings, finding => finding.Path == path && finding.Kind == FileObservationFindingKind.MetadataChanged);
    }

    [Fact]
    public void A_change_while_arming_refuses_the_baseline()
    {
        var early = NewFile("early.txt");
        var late = NewFile("late.txt");
        var replacement = NewFile("replacement.txt");
        IEnumerable<string> Paths()
        {
            yield return early;
            MoveReplace(replacement, early);
            yield return late;
        }

        using var observation = FileWriteObservation.Arm(Paths(), TestContext.Current.CancellationToken);
        var error = Assert.Throws<FileObservationUnavailableException>(() =>
            observation.CaptureBaseline(TestContext.Current.CancellationToken));
        Assert.Equal(early, error.Path);
    }

    [Fact]
    public void Cancellation_while_arming_releases_requests()
    {
        var early = NewFile("early.txt");
        var late = NewFile("late.txt");
        using var cancelled = new CancellationTokenSource();
        IEnumerable<string> Paths()
        {
            yield return early;
            cancelled.Cancel();
            yield return late;
        }

        Assert.Throws<OperationCanceledException>(() => FileWriteObservation.Arm(Paths(), cancelled.Token));
        MoveReplace(late, early);
    }

    [Fact]
    public void Native_io_cancellation_invalidates_the_request_without_attributing_a_write()
    {
        var path = NewFile("model.txt");
        using var port = new FileOplockPort();
        using var file = FileOplock.Arm(path, port);
        Assert.Null(file.ReadCompletion());

        file.Cancel();

        Assert.True(SpinWait.SpinUntil(() => file.ReadCompletion() is not null, Deadline));
        var evidence = file.ReadCompletion();
        Assert.NotNull(evidence);
        Assert.Equal(FileObservationFindingKind.CoverageLost, evidence.Kind);
        Assert.Equal(995, evidence.NativeError);
    }

    [Fact]
    public void Writable_mapping_requested_during_observation_breaks_coverage()
    {
        var path = NewFile("mapped.txt");
        using var observation = Arm(path);
        observation.CaptureBaseline(TestContext.Current.CancellationToken);

        using var mapping = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0,
            MemoryMappedFileAccess.ReadWrite);
        using var view = mapping.CreateViewAccessor();
        view.Write(0, (byte)66);
        view.Write(0, (byte)65);
        view.Flush();

        Assert.Contains(observation.Verify(TestContext.Current.CancellationToken),
            finding => finding.Path == path && finding.Kind == FileObservationFindingKind.OplockBroken);
    }

    [Fact]
    public void A_later_write_does_not_change_the_completed_cutoff_result()
    {
        var path = NewFile("model.txt");
        using var observation = Arm(path);
        observation.CaptureBaseline(TestContext.Current.CancellationToken);

        var earlier = observation.Verify(TestContext.Current.CancellationToken);
        File.WriteAllText(path, "BBBB");

        Assert.Empty(earlier);
        Assert.Contains(observation.Verify(TestContext.Current.CancellationToken),
            finding => finding.Path == path && finding.Kind == FileObservationFindingKind.OplockBroken);
    }

    [Fact]
    public void Existing_writable_mapping_refuses_preflight()
    {
        var path = NewFile("mapped.txt");
        using var mapping = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0,
            MemoryMappedFileAccess.ReadWrite);
        using var view = mapping.CreateViewAccessor();

        var error = Assert.Throws<FileObservationUnavailableException>(() => Arm(path));
        Assert.Equal(path, error.Path);
        Assert.Equal(300, Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode);
    }

    [Fact]
    public void Unproved_storage_is_refused_before_dispatch()
    {
        const string unc = @"\\unproved-server\volume\file.txt";
        var error = Assert.Throws<FileObservationUnavailableException>(() =>
            FileWriteObservation.Arm([unc], TestContext.Current.CancellationToken));
        Assert.Equal(unc, error.Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_completes_during_a_deliberately_occupied_sta(bool useReplaceFile)
    {
        var path = NewFile("model.txt");
        var replacement = NewFile("replacement.txt", "BBBB");
        var token = TestContext.Current.CancellationToken;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verified = new TaskCompletionSource<IReadOnlyList<FileObservationFinding>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var sta = new Thread(() =>
        {
            try
            {
                using var observation = Arm(path);
                observation.CaptureBaseline(token);
                ready.SetResult();
                if (!resume.Wait(Deadline, token))
                    throw new TimeoutException("The test did not release the simulated busy STA.");
                verified.SetResult(observation.Verify(token));
            }
            catch (Exception error)
            {
                if (!ready.TrySetException(error))
                    verified.TrySetException(error);
            }
        }) { IsBackground = true };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        try
        {
            await ready.Task.WaitAsync(Deadline, token);
            var elapsed = await Task.Run(() =>
            {
                var start = Stopwatch.GetTimestamp();
                if (useReplaceFile)
                    File.Replace(replacement, path, null);
                else
                    MoveReplace(replacement, path);
                return Stopwatch.GetElapsedTime(start);
            }, token).WaitAsync(Deadline, token);
            TestContext.Current.TestOutputHelper?.WriteLine($"Replacement took {elapsed.TotalMilliseconds:F3} ms.");
            Assert.Equal("BBBB", File.ReadAllText(path));
            Assert.False(verified.Task.IsCompleted);
        }
        finally
        {
            resume.Set();
            Assert.True(sta.Join(Deadline));
        }

        var findings = await verified.Task.WaitAsync(Deadline, token);
        Assert.Contains(findings, finding => finding.Path == path && finding.Kind == FileObservationFindingKind.OplockBroken);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string NewFile(string name, string contents = "AAAA")
    {
        var drive = new DriveInfo(Path.GetPathRoot(_directory)!);
        Assert.SkipUnless(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100) &&
            drive.DriveType == DriveType.Fixed && drive.DriveFormat == "NTFS",
            "The file observation probe requires Windows 11 24H2 or later with local NTFS temporary storage.");
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, contents);
        return path;
    }

    private static FileWriteObservation Arm(string path) =>
        FileWriteObservation.Arm([path], TestContext.Current.CancellationToken);

    private static FileStream OpenWriter(string path) =>
        new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);

    private static void WriteAndRevert(FileStream writer)
    {
        writer.Position = 0;
        writer.WriteByte(66);
        writer.Flush(flushToDisk: true);
        writer.Position = 0;
        writer.WriteByte(65);
        writer.Flush(flushToDisk: true);
    }

    private static void MoveReplace(string source, string target)
    {
        if (!MoveFileEx(source, target, 1))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string source, string target, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileTime(SafeFileHandle file, nint creation, nint access, ref long lastWrite);
}
