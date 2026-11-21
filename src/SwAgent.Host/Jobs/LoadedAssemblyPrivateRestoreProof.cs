using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;
using SwHiddenOpen;

namespace SwAgent.Host.Jobs;

internal static class LoadedAssemblyPrivateRestoreProof
{
    internal sealed record ProofReceipt(string Path, WriteFileState File, int? SolveStampDelta = null);

    internal static ProofReceipt VerifyPrivateRestore(AttachedInstance instance, ModelDoc2 source, OutputDirectory storage,
        LivePartLoadedParent guard, string targetPath, string parentArchive, string childArchive, string siblingArchive,
        double childMetres, LivePartState expectedChild, bool rehearseSolve, WorkerJournal journal, Action<JobFinding> report,
        Action<string> checkpoint, CancellationToken cancel, double? splitFollowerDepth = null)
    {
        if (splitFollowerDepth is not null && rehearseSolve)
            throw new IOException("The exact interrupted split archive is measured without solving it.");
        var app = (ISldWorks)instance.App;
        var paths = PathIdentity.Comparer;
        using var ui = new UiDocumentScope();
        var originals = ui.Inventory(app).ToHashSet();
        if (originals.Count != 3 || ui.Active(app) != ui.Identify(source) ||
            !originals.Select(doc => doc.Path).ToHashSet(paths).SetEquals([guard.Path, targetPath, guard.SiblingPath]))
            throw new IOException("The exact original assembly inventory is unavailable for private restore proof.");
        var sourceNames = Components(source, targetPath, guard.SiblingPath);
        var sources = new[] { parentArchive, childArchive, siblingArchive };
        var retained = sources.Select(LivePartWritePreflight.ReadFile).ToArray();
        using var originalParentPin = storage.OpenForBackup(Path.GetFileName(parentArchive));
        using var originalChildPin = storage.OpenForBackup(Path.GetFileName(childArchive));
        using var originalSiblingPin = storage.OpenForBackup(Path.GetFileName(siblingArchive));
        var retainedPins = new[] { originalParentPin, originalChildPin, originalSiblingPin };
        for (var index = 0; index < retainedPins.Length; index++)
            RequireArchive(retainedPins[index], retained[index]);
        var tag = Guid.NewGuid().ToString("N");
        var parentPath = Stage(parentArchive, $"private-parent-{tag}.SLDASM", retained[0]);
        var childPath = Stage(childArchive, $"private-child-{tag}.SLDPRT", retained[1]);
        var siblingPath = Stage(siblingArchive, $"private-sibling-{tag}.SLDPRT", retained[2]);
        var dependencies = new HashSet<string>([childPath, siblingPath], paths);
        if (!ClosedPartReferenceGraph.ReadDirect(app, parentPath).ToHashSet(paths).SetEquals([targetPath, guard.SiblingPath]) ||
            ClosedPartReferenceGraph.ReadDirect(app, childPath).Length != 0 ||
            ClosedPartReferenceGraph.ReadDirect(app, siblingPath).Length != 0 ||
            !app.ReplaceReferencedDocument(parentPath, targetPath, childPath) ||
            !app.ReplaceReferencedDocument(parentPath, guard.SiblingPath, siblingPath) ||
            !ClosedPartReferenceGraph.ReadDirect(app, parentPath).ToHashSet(paths).SetEquals(dependencies))
            throw new IOException("The exact closed private parent could not rebase both references.");

        var rehearsed = Path.Combine(storage.Path, $"private-solved-{tag}.SLDASM");
        var proofPath = Path.Combine(storage.Path, $"private-proof-{tag}.json");
        var trace = new JsonArray();
        int? solveStampDelta = null;
        var measured = new JsonObject { ["privateReads"] = trace, ["expectedParentContent"] = guard.ContentSha256,
            ["expectedMate"] = guard.MateSha256, ["expectedChild"] = childMetres, ["expectedSibling"] = guard.SiblingMetres,
            ["expectedSplitFollowerDepth"] = splitFollowerDepth,
            ["retained"] = JsonSerializer.SerializeToNode(sources.Zip(retained, (path, file) => new { path, file })),
            ["privateParent"] = parentPath, ["privateChild"] = childPath, ["privateSibling"] = siblingPath,
            ["prospectiveFinalParent"] = rehearseSolve ? rehearsed : null };
        FlushProof();
        try
        {
            Read(parentPath, rehearseSolve);
            if (rehearseSolve)
                Read(rehearsed, solve: false);
            for (var index = 0; index < retainedPins.Length; index++)
            {
                RequireArchive(retainedPins[index], retained[index]);
            }
            if (!sources.Select(LivePartWritePreflight.ReadFile).SequenceEqual(retained))
                throw new IOException("An original native archive changed during its private assembly proof.");
            measured["retainedArchivesUnchanged"] = true;
        }
        finally
        {
            FlushProof();
        }
        return new(proofPath, LivePartWritePreflight.ReadFile(proofPath), solveStampDelta);

        void FlushProof()
        {
            storage.RequireCurrent();
            AtomicFile.Write(proofPath, JsonSerializer.SerializeToUtf8Bytes(measured), flushToDisk: true);
        }

        void Read(string privateParent, bool solve)
        {
            cancel.ThrowIfCancellationRequested();
            storage.RequireCurrent();
            var openTrace = new JsonArray();
            var phase = new JsonObject { ["prospectiveRehearsal"] = solve, ["opens"] = openTrace };
            trace.Add(phase);
            string[] ownedPaths = [childPath, siblingPath, privateParent];
            var baseline = ownedPaths.Select(LivePartWritePreflight.ReadFile).ToArray();
            var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
            using var claim = new HiddenOpenClaim();
            using var reads = new NativeReads();
            var owned = new List<UiDocument>(3);
            var attempts = new Dictionary<string, ScopedHiddenOpenEntry>(paths);
            string? cleanupProblem = null;
            try
            {
                ModelDoc2 child, sibling, parent;
                using (var gate = HiddenOpenLock.Enter(host.SessionIdentity, _ => { }, cancel))
                {
                    claim.Acquire(gate, ownedPaths);
                    gate.Repair(host.SetDocumentVisible, host.GetDocumentVisible, _ => { });
                    var defaults = new[] { host.GetDocumentVisible(1), host.GetDocumentVisible(2), host.GetDocumentVisible(3) };
                    gate.Record(type => defaults[type - 1]);
                    try
                    {
                        host.SetDocumentVisible(false, (int)swDocumentTypes_e.swDocPART);
                        host.SetDocumentVisible(false, (int)swDocumentTypes_e.swDocASSEMBLY);
                        child = Open(childPath, swDocumentTypes_e.swDocPART);
                        sibling = Open(siblingPath, swDocumentTypes_e.swDocPART);
                        parent = Open(privateParent, swDocumentTypes_e.swDocASSEMBLY);
                    }
                    finally { gate.Restore(type => defaults[type - 1], host.SetDocumentVisible, host.GetDocumentVisible, _ => { }); }
                }
                using var privateChild = LivePartState.Capture(child, LivePartLoadedParent.Dimension, cancel, compareStrict: true);
                using var privateSibling = LivePartState.Capture(sibling, LivePartLoadedParent.Dimension, cancel, compareStrict: true);
                if (privateChild.Dirty || privateSibling.Dirty ||
                    !expectedChild.SameModel(privateChild, (PartDoc)child) ||
                    privateSibling.NativeContentSha256() != guard.SiblingStateSha256 ||
                    !LivePartDimension.SameValue(privateSibling.Metres, guard.SiblingMetres))
                    throw new IOException("The privately referenced children did not reproduce the agreed native pair.");
                var names = Components(parent, childPath, siblingPath);
                if (names.Item1 == names.Item2 || sourceNames.Item1 == sourceNames.Item2)
                    throw new IOException("The private component name mapping is ambiguous.");
                var nameMap = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [names.Item1] = sourceNames.Item1,
                    [names.Item2] = sourceNames.Item2,
                };
                if (!solve && parent.GetSaveFlag())
                    throw new IOException("The independent private parent acquired a save flag.");
                if (solve)
                {
                    var beforeSolve = parent.GetUpdateStamp();
                    phase["parentStampBeforeSolve"] = beforeSolve;
                    phase["parentSaveFlagBeforeSolve"] = parent.GetSaveFlag();
                    if (!parent.EditRebuild3() || !parent.ForceRebuild3(true))
                        throw new IOException("The private prospective parent could not solve.");
                    var afterSolve = parent.GetUpdateStamp();
                    phase["parentStampAfterSolve"] = afterSolve;
                    if (afterSolve < beforeSolve || !parent.GetSaveFlag())
                        throw new IOException("The private prospective parent did not establish an exact stamp delta and dirty result.");
                    solveStampDelta = checked(afterSolve - beforeSolve);
                    phase["prospectiveParentSaveFlagAtCheckpoint"] = true;
                    FlushProof();
                    checkpoint("private-closure");
                }
                var mappedContent = LoadedAssemblyRestoreEvidence.ReadParentContent(parent,
                    ReadModelState.Capture(parent, full: true, cancel), cancel, nameMap);
                phase["mappedParentContent"] = mappedContent;
                phase["parentDirty"] = parent.GetSaveFlag();
                phase["childContent"] = privateChild.NativeContentSha256();
                phase["siblingContent"] = privateSibling.NativeContentSha256();
                phase["childMetres"] = privateChild.Metres;
                phase["siblingMetres"] = privateSibling.Metres;
                if (child.GetSaveFlag() || sibling.GetSaveFlag() || mappedContent != guard.ContentSha256)
                    throw new IOException("The independent parent did not preserve the strict content beyond the two exact mapped instances.");
                var mate = LoadedAssemblyMateEvidence.Read(parent, childPath, childMetres, siblingPath, guard.SiblingMetres,
                    splitFollowerDepth, endpoint => phase["mateEndpoint"] = JsonSerializer.SerializeToNode(endpoint));
                var mateHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(mate with { FixedPath = targetPath })));
                phase["mappedMate"] = mateHash;
                phase["mappedMateState"] = JsonSerializer.SerializeToNode(mate with { FixedPath = targetPath });
                FlushProof();
                if (!paths.Equals(mate.FixedPath, childPath) || mateHash != guard.MateSha256)
                    throw new IOException("The independent private mate did not verify in its solved state.");
                if (solve)
                {
                    if (ui.Active(app) != ui.Identify(source) ||
                        !ui.Inventory(app).ToHashSet().SetEquals(originals.Concat(owned)) ||
                        !ownedPaths.Select(LivePartWritePreflight.ReadFile).SequenceEqual(baseline))
                        throw new IOException("The exact private solve input changed before saving its derivative.");
                    LiveStepSource.SaveNativeCopy(parent, rehearsed);
                }
            }
            finally
            {
                var remaining = owned.ToHashSet();
                foreach (var identity in owned.AsEnumerable().Reverse())
                {
                    var inventory = ui.Inventory(app).ToHashSet();
                    if (ui.Active(app) != ui.Identify(source) || !originals.IsSubsetOf(inventory) ||
                        inventory.Any(doc => !originals.Contains(doc) && !remaining.Contains(doc)))
                    {
                        cleanupProblem = "The private assembly cleanup retained its remaining windows after ownership changed.";
                        break;
                    }
                    remaining.Remove(identity);
                    if (!inventory.Contains(identity))
                        continue;
                    var model = reads.Add(app.GetOpenDocumentByName(identity.Path) as ModelDoc2);
                    if (model is null || model.Visible || !model.IsOpenedReadOnly() || ui.Identify(model) != identity)
                    {
                        cleanupProblem = "The exact private native copy could not be identified for cleanup.";
                        break;
                    }
                    app.QuitDoc(identity.Path);
                }
                var finalPaths = ui.Inventory(app).Select(document => document.Path).ToHashSet(paths);
                journal.Remove(attempts.Values.Where(entry => !finalPaths.Contains(entry.Path)).Select(entry => entry.Id).ToArray());
                foreach (var pending in attempts.Values.Where(entry => finalPaths.Contains(entry.Path)))
                    report(new("privateLoadedProofStillOpen", pending.Path,
                        "The exact private assembly proof could not confirm this window closed. Its cleanup journal is retained."));
            }
            if (cleanupProblem is not null)
                throw new IOException(cleanupProblem);
            if (!ui.Inventory(app).ToHashSet().SetEquals(originals) || ui.Active(app) != ui.Identify(source) ||
                !ownedPaths.Select(LivePartWritePreflight.ReadFile).SequenceEqual(baseline))
                throw new IOException("The private native verification changed an exact file or original window.");

            ModelDoc2 Open(string path, swDocumentTypes_e type)
            {
                cancel.ThrowIfCancellationRequested();
                if (!ui.Inventory(app).ToHashSet().SetEquals(originals.Concat(owned)) ||
                    ui.Active(app) != ui.Identify(source))
                    throw new IOException("The original session changed before opening its exact private copy.");
                var pending = new ScopedHiddenOpenEntry(JournalEntry.NewId(), DateTimeOffset.UtcNow, path,
                    [.. originals.Concat(owned).Select(doc => doc.Path)], [path]);
                journal.Append([pending]);
                attempts.Add(path, pending);
                var model = reads.Add(host.Open(path, (int)type, out var errors, out var warnings));
                if (model is null || model.Visible || !model.IsOpenedReadOnly() || !paths.Equals(model.GetPathName(), path) ||
                    (type == swDocumentTypes_e.swDocPART ? model is not PartDoc : model is not AssemblyDoc))
                    throw new IOException("The exact newly opened native copy did not have private read-only ownership.");
                var identity = ui.Identify(model);
                if (originals.Contains(identity) || owned.Contains(identity))
                    throw new IOException("The independent native copy aliased an existing model.");
                owned.Add(identity);
                var allowedWarnings = (solve || splitFollowerDepth is not null) && type == swDocumentTypes_e.swDocASSEMBLY
                    ? (int)swFileLoadWarning_e.swFileLoadWarning_NeedsRegen
                    : 0;
                openTrace.Add(new JsonObject { ["path"] = path, ["journal"] = pending.Id, ["errors"] = errors,
                    ["warnings"] = warnings, ["allowedWarnings"] = allowedWarnings });
                FlushProof();
                if (errors != 0 || (warnings & ~allowedWarnings) != 0 || !ui.Inventory(app).ToHashSet().SetEquals(originals.Concat(owned)))
                    throw new IOException($"The private native {type} copy opened with errors {errors}, warnings {warnings} or a changed inventory.");
                if (type == swDocumentTypes_e.swDocASSEMBLY &&
                    !ClosedPartReferenceGraph.ReadDirect(app, path).ToHashSet(paths).SetEquals(dependencies))
                    throw new IOException("The independently reopened parent did not resolve both exact private references.");
                // Prospective rebuild may change in-memory state anywhere in the private closure.
                // In this phase replay reports survivors without claiming authority to close them.
                if (!solve && splitFollowerDepth is null)
                {
                    if (model.GetSaveFlag())
                        throw new IOException("An exact private native copy opened dirty.");
                    journal.Replace(pending with { OwnedPaths = [path] });
                }
                return model;
            }
        }

        string Stage(string path, string leaf, WriteFileState expected)
        {
            using var pin = storage.OpenForBackup(Path.GetFileName(path));
            var copy = Path.Combine(storage.Path, leaf);
            RequireArchive(pin, expected);
            pin.CopyBackup(copy);
            var state = LivePartWritePreflight.ReadFile(copy);
            if (state.Identity == expected.Identity || state.Length != expected.Length || state.Sha256 != expected.Sha256)
                throw new IOException("An independent private derivative could not be verified.");
            return copy;
        }

        static void RequireArchive(OutputDirectory.OutputFile pin, WriteFileState expected)
        {
            var current = pin.ReadCurrentState();
            if (StepOutputInventory.Wire(current.Identity) != expected.Identity || current.Length != expected.Length || current.Sha256 != expected.Sha256)
                throw new IOException("An independently retained native archive changed during its private proof.");
        }

        (string, string) Components(ModelDoc2 model, string target, string other)
        {
            using var reads = new NativeReads();
            var native = ComObjects.AsArray(((AssemblyDoc)model).GetComponents(true));
            foreach (var value in native)
                reads.Add(value);
            if (native is not [Component2 a, Component2 b])
                throw new IOException("The source or private component inventory is not exact.");
            if (!paths.Equals(a.GetPathName(), target))
                (a, b) = (b, a);
            if (!paths.Equals(a.GetPathName(), target) || !paths.Equals(b.GetPathName(), other) ||
                a.ReferencedConfiguration != "Default" || b.ReferencedConfiguration != "Default")
                throw new IOException("The private archive does not bind both exact Default component paths.");
            return (a.Name2, b.Name2);
        }

    }
    private sealed class NativeReads : IDisposable
    {
        private readonly List<object> _items = [];

        internal T? Add<T>(T? value) where T : class
        {
            if (value is not null)
                _items.Add(value);
            return value;
        }

        public void Dispose()
        {
            for (var index = _items.Count - 1; index >= 0; index--)
                ComObjects.Release(_items[index]);
        }
    }
}
