# Native Windows NTFS feasibility probe. Uses only ordinary files in a new temporary directory.
param([string]$Parent = [IO.Path]::GetTempPath())

$ErrorActionPreference = 'Stop'
$parentPath = (Resolve-Path -LiteralPath $Parent).ProviderPath
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($parentPath))
if ($drive.DriveFormat -ne 'NTFS' -or $drive.DriveType -ne [IO.DriveType]::Fixed) {
    throw 'Run the probe on a local fixed NTFS volume.'
}

$source = @'
using System;
using System.ComponentModel;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public static class PhaseDFileProbe
{
    const int IoPending = 997;
    const int IoIncomplete = 996;
    const int CannotGrantOplock = 300;
    const uint Read = 1;
    const uint ReadHandle = 3;
    const uint RequestOplock = 0x90240;
    const uint Overlapped = 0x40000000;
    const uint BackupSemantics = 0x02000000;
    const uint ReplaceExisting = 1;
    static readonly FileShare ShareAll = FileShare.ReadWrite | FileShare.Delete;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputLength,
        IntPtr output, uint outputLength, IntPtr bytes, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetOverlappedResult(SafeFileHandle file, IntPtr overlapped, out uint bytes, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string source, string target, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileTime(SafeFileHandle file, IntPtr creation, IntPtr access, ref long lastWrite);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadDirectoryChangesW(SafeFileHandle file, IntPtr buffer, uint length, bool subtree,
        uint filter, IntPtr bytes, IntPtr overlapped, IntPtr completion);

    public static void Run(string root)
    {
        Case(root, "RH pre-existing writer writes and reverts", path =>
        {
            using (var writer = OpenWriter(path))
            {
                SuppressWriteTime(writer);
                RevertWrite(writer);
                var baseline = File.GetLastWriteTimeUtc(path);
                Assert(Oplock(path, ReadHandle, () => RevertWrite(writer)), "RH did not break");
                using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, ShareAll)))
                    Assert(File.GetLastWriteTimeUtc(path) == baseline && reader.ReadToEnd() == "AAAA",
                    "mtime or contents drifted");
            }
        });
        Case(root, "R alone prevents classic replacement", path =>
        {
            Assert(!Oplock(path, Read, () =>
            {
                if (MoveFileEx(path + ".new", path, ReplaceExisting) || Marshal.GetLastWin32Error() != 5)
                    throw new InvalidOperationException("expected MoveFileEx access denied while R was held");
            }), "unexpected R break");
            MoveReplace(path);
        });
        Case(root, "RH equal-length write with mtime restored", path =>
        {
            var baseline = File.GetLastWriteTimeUtc(path);
            Assert(Oplock(path, ReadHandle, () =>
            {
                File.WriteAllText(path, "CCCC");
                File.SetLastWriteTimeUtc(path, baseline);
            }), "RH did not break");
            Assert(File.GetLastWriteTimeUtc(path) == baseline && new FileInfo(path).Length == 4,
                "mtime or length drifted");
        });
        Case(root, "RH classic replacement", path =>
        {
            Assert(Oplock(path, ReadHandle, () => MoveReplace(path)), "RH did not break");
            Assert(File.ReadAllText(path) == "BBBB", "replacement did not complete");
        });
        Case(root, "RH ReplaceFile", path =>
        {
            Assert(Oplock(path, ReadHandle, () => File.Replace(path + ".new", path, null)), "RH did not break");
            Assert(File.ReadAllText(path) == "BBBB", "replacement did not complete");
        });
        Case(root, "RH exclusive writer", path =>
            Assert(Oplock(path, ReadHandle, () =>
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                    stream.WriteByte(66);
            }), "RH did not break"));
        Case(root, "RH rename/revert", path =>
            Assert(Oplock(path, ReadHandle, () =>
            {
                File.Move(path, path + ".renamed");
                File.Move(path + ".renamed", path);
            }), "RH did not break"));
        Case(root, "RH delete/recreate", path =>
            Assert(Oplock(path, ReadHandle, () =>
            {
                File.Delete(path);
                File.WriteAllText(path, "AAAA");
            }), "RH did not break"));
        Case(root, "RH ancestor rename/revert", path =>
            Assert(Oplock(path, ReadHandle, () =>
            {
                var parent = Path.GetDirectoryName(path);
                Directory.Move(parent, parent + ".renamed");
                Directory.Move(parent + ".renamed", parent);
            }), "RH did not break"));
        Case(root, "RH metadata read and compatible write open without write", path =>
            Assert(!Oplock(path, ReadHandle, () =>
            {
                Assert(new FileInfo(path).Length == 4, "length check failed");
                using (OpenWriter(path)) {}
            }), "unexpected RH break"));
        Case(root, "RH unavailable with existing writable mapping", path =>
        {
            using (var mapping = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0,
                                                               MemoryMappedFileAccess.ReadWrite))
            using (mapping.CreateViewAccessor())
                Oplock(path, ReadHandle, () => {}, CannotGrantOplock);
        });
        Case(root, "directory notifications miss open writer with suppressed mtime", path =>
        {
            using (var writer = OpenWriter(path))
            {
                SuppressWriteTime(writer);
                RevertWrite(writer);
                DirectoryWatch(path, writer, false);
            }
        });
        Case(root, "directory notification kernel buffer overflows", path =>
            DirectoryWatch(path, null, true));
    }

    static void Case(string root, string name, Action<string> action)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N")));
        var path = Path.Combine(dir.FullName, "data.tmp");
        File.WriteAllText(path, "AAAA");
        File.WriteAllText(path + ".new", "BBBB");
        action(path);
        Console.WriteLine("PASS  " + name);
    }

    static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static FileStream OpenWriter(string path)
    {
        return new FileStream(path, FileMode.Open, FileAccess.Write, ShareAll, 1);
    }

    static void SuppressWriteTime(FileStream writer)
    {
        long keep = -1;
        if (!SetFileTime(writer.SafeFileHandle, IntPtr.Zero, IntPtr.Zero, ref keep))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    static void RevertWrite(FileStream writer)
    {
        writer.Position = 0;
        writer.WriteByte(66);
        writer.Flush(true);
        writer.Position = 0;
        writer.WriteByte(65);
        writer.Flush(true);
    }

    static void MoveReplace(string path)
    {
        if (!MoveFileEx(path + ".new", path, ReplaceExisting))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    static SafeFileHandle OpenProbeHandle(string path, uint access, uint flags)
    {
        var file = CreateFile(path, access, (uint)ShareAll, IntPtr.Zero, 3, flags | Overlapped, IntPtr.Zero);
        if (file.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return file;
    }

    static void Clear(IntPtr address, int bytes)
    {
        for (var i = 0; i < bytes; i++) Marshal.WriteByte(address, i, 0);
    }

    static bool Oplock(string path, uint level, Action operation, int expectedArmError = IoPending)
    {
        using (var handle = OpenProbeHandle(path, 0, 0))
        using (var finished = new ManualResetEventSlim())
        {
            var buffer = Marshal.AllocHGlobal(128);
            var output = IntPtr.Add(buffer, 32);
            var overlapped = IntPtr.Add(buffer, 64);
            Thread release = null;
            try
            {
                Clear(buffer, 128);
                Marshal.WriteInt16(buffer, 0, 1);
                Marshal.WriteInt16(buffer, 2, 12);
                Marshal.WriteInt32(buffer, 4, (int)level);
                Marshal.WriteInt32(buffer, 8, 1);
                bool completed = DeviceIoControl(handle, RequestOplock, buffer, 12, output, 24,
                                                  IntPtr.Zero, overlapped);
                int error = Marshal.GetLastWin32Error();
                Assert(!completed && error == expectedArmError, "unexpected oplock arm result " + error);
                if (expectedArmError != IoPending) return false;

                bool broken = false;
                release = new Thread(() =>
                {
                    // Publish the state before closing. Closing acknowledges a break and releases any blocked rename.
                    uint bytes;
                    broken = GetOverlappedResult(handle, overlapped, out bytes, true) && bytes == 24;
                    handle.Dispose();
                    finished.Set();
                });
                release.Start();
                operation();
                return finished.Wait(TimeSpan.FromSeconds(1)) && broken;
            }
            finally
            {
                if (release != null)
                {
                    if (!handle.IsClosed)
                    {
                        try { CancelIoEx(handle, overlapped); }
                        catch (ObjectDisposedException) {}
                    }
                    release.Join();
                }
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    static void DirectoryWatch(string path, FileStream writer, bool overflow)
    {
        var directory = Path.GetDirectoryName(path);
        using (var handle = OpenProbeHandle(directory, 1, BackupSemantics))
        {
            var buffer = Marshal.AllocHGlobal(2048);
            var overlapped = IntPtr.Add(buffer, 1024);
            try
            {
                uint filter = overflow ? 0x01U : 0x18U; // file name, or size and last-write time
                Clear(overlapped, 32);
                if (!ReadDirectoryChangesW(handle, buffer, 1024, false, filter, IntPtr.Zero, overlapped, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                uint bytes;
                if (overflow)
                {
                    File.WriteAllText(Path.Combine(directory, "sentinel.tmp"), "");
                    Assert(GetOverlappedResult(handle, overlapped, out bytes, true) && bytes > 0,
                        "initial sentinel notification missing");
                    for (var i = 0; i < 128; i++)
                        File.WriteAllText(Path.Combine(directory, new string('a', 100) + i + ".tmp"), "");
                    Clear(overlapped, 32);
                    var started = ReadDirectoryChangesW(handle, buffer, 1024, false, filter, IntPtr.Zero,
                                                         overlapped, IntPtr.Zero);
                    var error = Marshal.GetLastWin32Error();
                    if (!started && error == 1022) return;
                    Assert(started, "directory watch restart error " + error);
                    var completed = GetOverlappedResult(handle, overlapped, out bytes, false);
                    error = Marshal.GetLastWin32Error();
                    Assert((completed && bytes == 0) || (!completed && error == 1022),
                        "expected lost directory records");
                }
                else
                {
                    RevertWrite(writer);
                    Thread.Sleep(500);
                    Assert(!GetOverlappedResult(handle, overlapped, out bytes, false)
                        && Marshal.GetLastWin32Error() == IoIncomplete, "unexpected directory write evidence");
                    writer.Dispose();
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
                    Assert(GetOverlappedResult(handle, overlapped, out bytes, true) && bytes > 0,
                        "positive control did not notify");
                }
            }
            finally
            {
                CancelIoEx(handle, overlapped);
                uint ignored;
                GetOverlappedResult(handle, overlapped, out ignored, true);
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
'@

Add-Type -TypeDefinition $source
$probeRoot = Join-Path $parentPath ('SwAgent-file-observation-' + [guid]::NewGuid().ToString('N'))
$probeDirectory = New-Item -ItemType Directory -Path $probeRoot
try {
    [PhaseDFileProbe]::Run($probeDirectory.FullName)
}
finally {
    # New, uniquely named child of the resolved parent. Use the verified path for cleanup.
    $cleanupPath = (Resolve-Path -LiteralPath $probeDirectory.FullName).ProviderPath
    if ($cleanupPath -eq $probeRoot -and (Split-Path -Parent $cleanupPath).TrimEnd('\') -eq $parentPath.TrimEnd('\')) {
        Remove-Item -LiteralPath $cleanupPath -Recurse -Force
    }
}