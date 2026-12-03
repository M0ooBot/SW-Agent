using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Spikes.Spike09;

internal sealed partial class Experiment
{
    private void RequireDisposablePath(string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(expected), folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The file is not the exact owned lifetime fixture.");
    }

    private void LockLifetime(ISldWorks app)
    {
        string assemblyPath = Path.Combine(folder, "LockLifetime.SLDASM");
        string lockPath = Path.Combine(folder, "~$LockLifetime.SLDASM");
        using (var created = new ComScope())
        {
            var assembly = New(app, SwInstalls.AssemblyTemplate(session.Version), created);
            RequireSave(Save(assembly, assemblyPath));
            RequireDisposablePath( assembly.GetPathName(), assemblyPath);
            Require(!assembly.IsOpenedReadOnly() && !assembly.GetSaveFlag(), "The native lifetime fixture must be writable and clean.");
        }
        var originalHash = Hash(assemblyPath);

        // The parent keeps this lease continuously, just as a bridge would across worker replacement.
        // Data access is read-only and the CAD process retains READ, WRITE and DELETE sharing.
        using var retained = ReadLock(lockPath);
        var original = LockIdentity.Read(retained.SafeFileHandle);
        using (var verification = ReadLock(lockPath))
            Require(LockIdentity.Read(verification.SafeFileHandle) == original, "The open fixture lock does not have a stable identity.");
        log.Event("lockLifetime.open", new { session.Pid, assemblyPath, lockPath, original, originalHash });

        string title;
        using (var close = new ComScope())
        {
            var assembly = close.Add(Docs.Find(app, assemblyPath)) ?? throw new InvalidOperationException("Assembly is not open.");
            RequireDisposablePath( assembly.GetPathName(), assemblyPath);
            title = assembly.GetTitle();
        }
        app.QuitDoc(title);
        var afterClose = Snap.Of(app);
        Require(afterClose.Readable && afterClose.Documents.All(document => document.Path != assemblyPath),
            "The owned fixture did not close while the witness handle was retained.");
        bool lockAbsent;
        try
        {
            using var remaining = ReadLock(lockPath);
            log.Event("lockLifetime.stillNamedAfterClose", new { identity = LockIdentity.Read(remaining.SafeFileHandle) });
            lockAbsent = false;
        }
        catch (FileNotFoundException) { lockAbsent = true; }
        log.Event("lockLifetime.closed", new { lockAbsent, pinnedIdentity = LockIdentity.Read(retained.SafeFileHandle) });
        Require(lockAbsent, "The lock remained openable by name after the assembly closed.");

        var reopened = Docs.Open(app, assemblyPath, swOpenDocOptions_e.swOpenDocOptions_Silent);
        Require(reopened is { Ok: true, Errors: 0, ReadOnly: false }, $"Could not reopen the writable assembly: {reopened}.");
        using var replacement = ReadLock(lockPath);
        var originalStillPinned = LockIdentity.Read(retained.SafeFileHandle);
        var replacementIdentity = LockIdentity.Read(replacement.SafeFileHandle);
        bool sameAssemblyBytes = Hash(assemblyPath) == originalHash;
        log.Event("lockLifetime.reopened", new { original, originalStillPinned, replacementIdentity, sameAssemblyBytes });
        Require(original == originalStillPinned && original != replacementIdentity && sameAssemblyBytes,
            "The file-lifetime witness did not distinguish close/reopen of identical native saved bytes.");
    }

    private static FileStream ReadLock(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Write | FileShare.Delete);
}

internal static class LockIdentity
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        internal ulong VolumeSerial;
        internal ulong Low;
        internal ulong High;
    }

    internal sealed record Identity(ulong VolumeSerial, ulong Low, ulong High);

    internal static Identity Read(SafeFileHandle handle)
    {
        const int fileIdInfo = 18;
        if (!GetFileInformationByHandleEx(handle, fileIdInfo, out var identity, (uint)Marshal.SizeOf<FileIdentity>()))
            throw new IOException($"Could not read the volume and file identity ({Marshal.GetLastPInvokeError()}).");
        return new(identity.VolumeSerial, identity.Low, identity.High);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out FileIdentity identity, uint size);
}
