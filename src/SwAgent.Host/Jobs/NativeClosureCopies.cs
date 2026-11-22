using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Creates independent archives and a closed private reference graph for a native part edit.</summary>
internal sealed class NativeClosureCopies : IDisposable
{
    internal sealed record Item(WriteClosureMember Member, string Archive, FileFingerprint ArchivedState,
        string WorkingPath, FileFingerprint WorkingState, FileObjectIdentity WorkingDirectory);

    private readonly FileWriteObservation _originals;
    private readonly Item[] _files;
    private readonly HashSet<FileObjectIdentity> _originalIdentities;

    private NativeClosureCopies(FileWriteObservation originals, Item[] files, HashSet<FileObjectIdentity> originalIdentities)
    {
        _originals = originals;
        _files = files;
        _originalIdentities = originalIdentities;
    }

    internal string Root => _files[0].WorkingPath;

    internal static NativeClosureCopies Capture(ISldWorks app, WriteNativeClosure closure, OutputDirectory backup,
        ClosedPartSnapshot root, CancellationToken cancel)
    {
        var originals = FileWriteObservation.Arm(closure.Members.Skip(1).Select(member => member.Path), cancel);
        try
        {
            originals.CaptureBaseline(cancel);
            using var scope = backup.CreateChild("native-closure");
            var files = new List<Item>(closure.Members.Count);
            var originalIdentities = closure.Members.Select(member => ClosedStepAct.Identity(member.State.Identity)).ToHashSet();
            var isolatedIdentities = new HashSet<FileObjectIdentity>(originalIdentities);
            for (var i = 0; i < closure.Members.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var member = closure.Members[i];
                using var item = scope.CreateChild(i.ToString("D8", CultureInfo.InvariantCulture));
                var archive = i == 0 ? root.Backup : Path.Combine(item.Path, "archived" + Path.GetExtension(member.Path));
                var clone = Path.Combine(item.Path, "private-" + i.ToString("D8", CultureInfo.InvariantCulture) + Path.GetExtension(member.Path));
                if (i != 0)
                    ClosedPartSnapshot.Copy(member.Path, archive);
                ClosedPartSnapshot.Copy(archive, clone);
                var archived = FileFingerprint.Read(archive);
                var working = FileFingerprint.Read(clone);
                if (!Matches(member.State, FileFingerprint.Read(member.Path)) ||
                    archived.Length != member.State.Length || !SameHash(archived.Sha256, member.State.Sha256) ||
                    working.Length != archived.Length || !SameHash(working.Sha256, archived.Sha256) ||
                    !isolatedIdentities.Add(archived.Identity) || !isolatedIdentities.Add(working.Identity))
                    throw new IOException($"Could not verify independent backup and workspace bytes for '{member.Path}'.");
                files.Add(new(member, archive, archived, clone, working, item.Identity));
            }

            var paths = files.ToDictionary(item => item.Member.Path, item => item.WorkingPath, PathIdentity.Comparer);
            for (var i = files.Count - 1; i >= 0; i--)
            {
                cancel.ThrowIfCancellationRequested();
                var item = files[i];
                using var folder = OutputDirectory.Pin(Path.GetDirectoryName(item.WorkingPath)!, item.WorkingDirectory);
                foreach (var reference in item.Member.References)
                    Swap(app, folder, item.WorkingPath, item.WorkingState.Identity, reference, paths[reference]);
                files[i] = item with { WorkingState = FileFingerprint.Read(item.WorkingPath) };
            }
            var result = new NativeClosureCopies(originals, [.. files], originalIdentities);
            result.RequirePrivateGraph(app, result.Root, cancel);
            result.VerifyProtectedFiles(cancel);
            scope.RequireCurrent();
            AtomicFile.Write(Path.Combine(scope.Path, "manifest.json"),
                JsonSerializer.SerializeToUtf8Bytes(files, JsonSerializerOptions.Web), flushToDisk: true);
            return result;
        }
        catch
        {
            originals.Dispose();
            throw;
        }
    }

    internal void RequirePrivateGraph(ISldWorks app, string staged, CancellationToken cancel)
    {
        var copies = _files.ToDictionary(file => file.Member.Path, file => file.WorkingPath, PathIdentity.Comparer);
        copies[_files[0].Member.Path] = staged;
        var members = _files.Select(file => new WriteClosureMember(copies[file.Member.Path], file.Member.State,
            [.. file.Member.References.Select(path => copies[path]).Order(PathIdentity.Comparer)])).ToDictionary(file => file.Path,
            PathIdentity.Comparer);
        var actual = ClosedPartReferenceGraph.Inspect(app, staged, cancel);
        if (actual.Count != members.Count)
            throw new IOException($"The private native file '{staged}' has an unexpected number of dependencies.");
        foreach (var node in actual)
        {
            if (!members.TryGetValue(node.Path, out var expected))
                throw new IOException($"Private native file '{staged}' resolved an unapproved dependency '{node.Path}'.");
            ClosedPartReferenceGraph.RequireSameReferences(node.Path, expected.References, node.References);
        }
    }

    internal void RestoreOriginalLinks(ISldWorks app, OutputDirectory work, string stage,
        FileObjectIdentity stagedIdentity, CancellationToken cancel)
    {
        var root = _files[0].Member;
        if (_originalIdentities.Contains(stagedIdentity))
            throw new IOException("The staged linked part aliases an original file.");
        var copies = _files.ToDictionary(file => file.Member.Path, file => file.WorkingPath, PathIdentity.Comparer);
        foreach (var path in root.References)
        {
            cancel.ThrowIfCancellationRequested();
            Swap(app, work, stage, stagedIdentity, copies[path], path);
        }
        var actual = ClosedPartReferenceGraph.Inspect(app, stage, cancel);
        var expected = _files.Select(file => file.Member).ToArray();
        expected[0] = root with { Path = stage };
        ClosedPartReferenceGraph.RequireGraph(stage, actual, expected);
        VerifyProtectedFiles(cancel);
    }

    internal void VerifyProtectedFiles(CancellationToken cancel)
    {
        foreach (var item in _files)
        {
            cancel.ThrowIfCancellationRequested();
            if (FileFingerprint.Read(item.Archive) != item.ArchivedState || FileFingerprint.Read(item.WorkingPath) != item.WorkingState)
                throw new IOException($"A private copy of '{item.Member.Path}' changed after relinking.");
        }
        foreach (var item in _files.Skip(1))
            if (!Matches(item.Member.State, FileFingerprint.Read(item.Member.Path)))
                throw new IOException($"Referenced part '{item.Member.Path}' changed during the native edit.");
        if (_originals.Verify(cancel) is { Count: > 0 } findings)
            throw new IOException($"Continuous observation could not verify referenced part '{findings[0].Path}'.");
    }

    internal void RequirePrivateDocuments(SldWorksHiddenDocHost host, string root, IReadOnlyList<OpenDocument> prior)
    {
        var originals = _files.Select(file => file.Member.Path).ToHashSet(PathIdentity.Comparer);
        var allowed = _files.Skip(1).Select(file => file.WorkingPath).ToHashSet(PathIdentity.Comparer);
        allowed.Add(root);
        foreach (var document in host.OpenDocuments())
        {
            var path = string.IsNullOrEmpty(document.Path) ? null : WritePreflight.Resolve(document.Path);
            if (path is not null &&
                (originals.Contains(path) || (File.Exists(path) && _originalIdentities.Contains(FileObjectIdentity.Read(path)))))
                throw new IOException($"Original dependency closure member '{path}' is open during a private edit.");
            if (!prior.Contains(document) && (path is null || document.Visible || !allowed.Contains(path)))
                throw new IOException($"A document outside the hidden private dependency closure opened: '{path ?? document.Title}'.");
        }
    }

    internal JsonNode Report() => JsonSerializer.SerializeToNode(_files.Select(file => new
    {
        file.Member.Path,
        file.Member.State,
        file.Member.References,
        file.Archive,
        file.ArchivedState,
    }), JsonSerializerOptions.Web)!;

    public void Dispose() => _originals.Dispose();

    private static void Swap(ISldWorks app, OutputDirectory directory, string privateFile, FileObjectIdentity expected,
        string oldReference, string newReference)
    {
        using var file = directory.PinForInPlaceEdit(Path.GetFileName(privateFile), expected);
        if (!app.ReplaceReferencedDocument(privateFile, oldReference, newReference))
            throw new IOException($"Could not prove the reference change in the closed private file '{privateFile}' from '{oldReference}' to '{newReference}'.");
    }

    private static bool Matches(WriteFileState expected, FileFingerprint actual) =>
        actual.Identity == ClosedStepAct.Identity(expected.Identity) && actual.Length == expected.Length &&
            SameHash(actual.Sha256, expected.Sha256);

    private static bool SameHash(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
