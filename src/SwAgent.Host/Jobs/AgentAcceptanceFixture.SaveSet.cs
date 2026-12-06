#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class AgentAcceptanceFixture
{
    private static JsonObject ReopenSavedAssembly(ISldWorks app, HiddenDoc<ModelDoc2> hidden, string fixtureInstance, string path,
        string expectedHash, string expectedChildren, FrameInputHold hold, CancellationToken cancel)
    {
        var directory = RequireSaveSetFixturePath(fixtureInstance, path, assembly: true);
        var supplied = JsonSerializer.Deserialize<Dictionary<string, string>>(expectedChildren);
        if (supplied is not { Count: 2 } || supplied.Any(item => !ClosedStepPlan.IsPartLeaf(item.Key) ||
                item.Value is not { Length: 64 } || !item.Value.All(char.IsAsciiHexDigit)))
            throw new IOException("Supply both expected saved child leaves and hashes.");
        var children = supplied.ToDictionary(item => Path.Combine(directory, item.Key), item => item.Value, PathIdentity.Comparer);
        var expected = children.ToDictionary(PathIdentity.Comparer);
        expected.Add(path, expectedHash);
        var state = AgentDocuments.Inventory(app);
        if (state.Length != expected.Count || state.Any(doc => !expected.ContainsKey(doc.Path) ||
                doc.Dirty || !AgentDocuments.IsOriginatingDocument(doc.DocumentRef)))
            throw new IOException("Independent reopen needs only the exact clean worker-owned assembly and its already saved child fixtures.");
        foreach (var item in expected)
            RequireHash(item.Key, item.Value);
        var baseline = state.Single(doc => PathIdentity.Comparer.Equals(doc.Path, path));
        using (var assembly = AgentDocuments.Resolve(app, baseline.DocumentRef))
        {
            if (assembly.Model is not AssemblyDoc ||
                !children.Keys.ToHashSet(PathIdentity.Comparer).SetEquals(
                    AgentAssemblySnapshot.Read(assembly.Model, cancel).Components.Select(item => item.Path)))
                throw new IOException("The owned live assembly did not reference exactly the expected saved child set.");
        }

        foreach (var document in state.OrderByDescending(doc => doc.Type))
        {
            var inventory = AgentDocuments.Inventory(app);
            if (!inventory.Contains(document))
            {
                if (inventory.Any(doc => PathIdentity.Comparer.Equals(doc.Path, document.Path)))
                    throw new IOException("A fixture identity changed before independent reopen.");
                continue;
            }
            AgentDocuments.RequireUniqueCloseAlias(inventory, document);
            RequireHold();
            app.CloseDoc(document.Title);
            if (AgentDocuments.Inventory(app).Any(doc => doc.DocumentRef == document.DocumentRef))
                throw new IOException($"The disposable fixture '{document.Title}' did not close.");
        }
        ClosedNeutralImport.RequireEmpty(app);
        RequireHold();
        var resolved = hidden.With(path, model =>
        {
            var components = ComObjects.AsArray(((AssemblyDoc)model).GetComponents(false));
            try
            {
                var found = new HashSet<string>(PathIdentity.Comparer);
                foreach (var row in components)
                {
                    if (row is not Component2 occurrence)
                        throw new IOException("A reopened occurrence is unreadable.");
                    var child = occurrence.GetModelDoc2();
                    try
                    {
                        if (child is not PartDoc || child is not ModelDoc2 part ||
                            !children.TryGetValue(part.GetPathName(), out var digest) ||
                            !PathIdentity.Comparer.Equals(occurrence.GetPathName(), part.GetPathName()) ||
                            !found.Add(part.GetPathName()))
                            throw new IOException($"Reopened occurrence '{occurrence.Name2}' did not load the exact expected native part.");
                        RequireHash(part.GetPathName(), digest);
                    }
                    finally { ComObjects.Release(child); }
                }
                if (!found.SetEquals(children.Keys))
                    throw new IOException("The independently reopened assembly did not resolve both saved parts.");
                return found.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            finally
            {
                foreach (var component in components)
                    ComObjects.Release(component);
            }
        }, cancel, allowedOpenWarnings: 0);
        ClosedNeutralImport.RequireEmpty(app);
        foreach (var item in expected)
            RequireHash(item.Key, item.Value);
        return new JsonObject
        {
            ["assembly"] = path,
            ["assemblySha256"] = expectedHash,
            ["startedWithEmptyInventory"] = true,
            ["resolvedChildPaths"] = JsonSerializer.SerializeToNode(resolved),
            ["childSha256"] = JsonSerializer.SerializeToNode(children),
        };

        static void RequireHash(string file, string hash)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(LivePartWritePreflight.ReadFile(file).Sha256, hash))
                throw new IOException($"The disposable native file '{file}' did not match its expected saved digest.");
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            if (!hold.IsHolding)
                throw new IOException("SolidWorks input was released during independent reopen.");
        }
    }
    private static JsonObject CloseSaveSetPart(ISldWorks app, string fixtureInstance, string path, string hash, FrameInputHold hold)
    {
        _ = RequireSaveSetFixturePath(fixtureInstance, path, assembly: false);
        AgentDocumentState[] inventory = AgentDocuments.Inventory(app);
        foreach (var document in inventory)
        {
            _ = RequireSaveSetFixturePath(fixtureInstance, document.Path, assembly: false);
            if (document.Dirty || !AgentDocuments.IsOriginatingDocument(document.DocumentRef))
                throw new IOException("The save-set teardown only closes clean, owned parts in the pinned fixture.");
        }
        return CloseSavedStudy(app, path, hash, hold);
    }

    private static JsonObject MeasureOwnedSplineSave(ISldWorks app, string fixtureInstance, string documentRef,
        string path, FrameInputHold hold, CancellationToken cancel)
    {
        var folder = RequireSaveSetFixturePath(fixtureInstance, path, assembly: false);
        using var output = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
        using var live = AgentDocuments.Resolve(app, documentRef);
        var state = live.State;
        var bystanders = AgentDocuments.Inventory(app).Where(doc => doc.DocumentRef != documentRef).ToArray();
        if (live.Model is not PartDoc part || state.DocumentRef != documentRef || !state.Visible ||
            state.Path.Length != 0 ||
            !AgentDocuments.IsOriginatingDocument(documentRef) || AgentDocuments.BodyCount(part) != 1 ||
            bystanders.Any(doc => !IsSavedFixture(doc)) || !IsActive(state))
            throw new IOException("The diagnostic needs the exact active, worker-owned untitled spline part, one solid, and only clean owned fixture bystanders.");

        AgentDocuments.RequireCheckpointPart(live.Model, state);
        var bystanderStates = bystanders.ToDictionary(doc => doc, doc => LivePartWritePreflight.ReadFile(doc.Path));
        if (!BystandersMatch())
            throw new IOException("The saved bystanders changed while their native file identities and digests were recorded.");

        var leaf = Path.GetFileName(path);
        var backupLeaf = Path.GetFileNameWithoutExtension(leaf) + "-before.sldprt";
        var backup = Path.Combine(folder, backupLeaf);
        if (output.Find(leaf) is not null || output.Find(backupLeaf) is not null ||
            output.Find("~$" + leaf) is not null || output.Find("~$" + backupLeaf) is not null)
            throw new IOException("The diagnostic requires vacant destinations and lock paths.");
        var before = Capture(state.Configuration!);
        if (before.Ranges.Length == 0)
            throw new IOException("The disposable part has no readable equation-driven spline ranges.");

        using var backupPin = Reserve(backupLeaf);
        if (!IsActive(state) || !BystandersMatch())
            throw new IOException("The live fixture or a saved bystander changed before the private backup.");
        RequireSaved(Save(backup, copy: true));
        var backupFile = LivePartWritePreflight.ReadFile(backup);
        var afterBackup = Capture(state.Configuration!);
        if (backupFile.Length == 0 || AgentDocuments.Observe(app, live.Model) != state ||
            !IsActive(state) ||
            before.Content != afterBackup.Content || !before.Ranges.SequenceEqual(afterBackup.Ranges) || !BystandersMatch())
            throw new IOException("The private backup did not capture the exact unchanged live fixture.");

        using var targetPin = Reserve(leaf);
        var reservation = output.Find(leaf);
        if (reservation is null || output.Find("~$" + leaf) is not null || !IsActive(state) || !BystandersMatch())
            throw new IOException("The exact diagnostic file, active fixture or saved bystander changed before native save.");
        var errors = new List<string>();
        var attempted = false;
        bool? nativeSaved = null;
        int? nativeErrors = null, nativeWarnings = null;
        Audit("native-save", () =>
        {
            var reply = Save(path, copy: false, () => attempted = true);
            (nativeSaved, nativeErrors, nativeWarnings) = reply;
            RequireSaved(reply);
        });

        AgentDocumentState? afterState = null;
        (string Content, LivePartStructure.FixtureRawRange[] Ranges)? after = null;
        if (attempted)
        {
            Audit("live-observation", () =>
            {
                var observed = AgentDocuments.Observe(app, live.Model);
                afterState = observed;
                if (observed.DocumentRef != documentRef || live.Model is not PartDoc ||
                    string.IsNullOrEmpty(observed.Configuration))
                    throw new IOException("The exact saved live part could not be identified for read-only measurement.");
                after = Capture(observed.Configuration);
            });
        }

        bool? unchanged = after is { } captured ? before.Content == captured.Content : null;
        bool? rawUnchanged = after is { } ranges ? before.Ranges.SequenceEqual(ranges.Ranges) : null;
        if (afterState is { } observedState)
        {
            Audit("live-state", () =>
            {
                if (observedState.DocumentRef != documentRef || !observedState.Visible || observedState.Dirty ||
                    observedState.Configuration != state.Configuration || !IsActive(observedState) ||
                    !PathIdentity.Comparer.Equals(observedState.Path, path))
                    throw new IOException("The non-copy save did not preserve the exact fixture and expected new live path.");
                AgentDocuments.RequireCheckpointPart(live.Model, observedState);
            });
        }

        WriteFileState? saved = null;
        Audit("destination", () =>
        {
            if (output.Find(leaf) != reservation)
                throw new IOException("The native destination did not retain its reserved file identity.");
            saved = LivePartWritePreflight.ReadFile(path);
            if (saved.Length == 0)
                throw new IOException("The non-copy save did not produce a native fixture.");
        });
        var backupPreserved = Audit("backup", () =>
        {
            if (LivePartWritePreflight.ReadFile(backup) != backupFile)
                throw new IOException("The private native backup changed.");
        });
        var bystandersPreserved = Audit("bystanders", () =>
        {
            if (!BystandersMatch())
                throw new IOException("A saved fixture bystander's live state or native file changed.");
        });
        var inputHeld = Audit("hold", () =>
        {
            if (!hold.IsHolding)
                throw new IOException("SolidWorks input was released during the diagnostic.");
        });

        return JsonSerializer.SerializeToNode(new
        {
            before = state,
            after = afterState,
            beforeContent = before.Content,
            afterBackupContent = afterBackup.Content,
            afterContent = after?.Content,
            beforeRanges = before.Ranges,
            afterBackupRanges = afterBackup.Ranges,
            afterRanges = after?.Ranges,
            contentUnchanged = unchanged,
            rawRangesUnchanged = rawUnchanged,
            difference = unchanged == false ? AgentDocuments.FirstContentDifference(before.Content, after!.Value.Content) : null,
            destination = path,
            sha256 = saved?.Sha256,
            backup,
            backupSha256 = backupFile.Sha256,
            backupPreserved,
            bystandersPreserved,
            inputHeld,
            saveAttempted = attempted,
            nativeSaved,
            nativeErrors,
            nativeWarnings,
            auditPassed = errors.Count == 0 && attempted && after is not null,
            passed = errors.Count == 0 && attempted && unchanged == true && rawUnchanged == true,
            auditErrors = errors,
            savedBystanders = bystanderStates.Select(item => new { document = item.Key, file = item.Value }),
        }, JsonSerializerOptions.Web)!.AsObject();

        bool Audit(string stage, Action check)
        {
            try
            {
                cancel.ThrowIfCancellationRequested();
                check();
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException
                or OperationCanceledException || LivePartStructure.IsComFailure(error))
            {
                errors.Add($"{stage}: {error.Message}");
                return false;
            }
        }

        bool IsActive(AgentDocumentState expected)
        {
            var active = app.ActiveDoc;
            try { return active is ModelDoc2 model && AgentDocuments.Observe(app, model) == expected; }
            finally { ComObjects.Release(active); }
        }

        bool IsSavedFixture(AgentDocumentState doc) =>
            doc.Type == (int)swDocumentTypes_e.swDocPART && !doc.Dirty && doc.Path.Length != 0 &&
            AgentDocuments.IsOriginatingDocument(doc.DocumentRef) &&
            PathIdentity.Comparer.Equals(RequireSaveSetFixturePath(fixtureInstance, doc.Path, assembly: false), folder);

        bool BystandersMatch()
        {
            output.RequireCurrent();
            return bystanderStates.Keys.ToHashSet().SetEquals(
                       AgentDocuments.Inventory(app).Where(doc => doc.DocumentRef != documentRef)) &&
                   bystanderStates.All(item => LivePartWritePreflight.ReadFile(item.Key.Path) == item.Value);
        }

        (string Content, LivePartStructure.FixtureRawRange[] Ranges) Capture(string configuration) =>
            LivePartStructure.MeasureFixtureRanges(() =>
                AgentDocuments.ReadCheckpointContent(live.Model, configuration, cancel, ownedArtifact: true));

        Microsoft.Win32.SafeHandles.SafeFileHandle Reserve(string name)
        {
            output.RequireCurrent();
            FileObjectIdentity identity;
            using (var created = new FileStream(Path.Combine(folder, name), FileMode.CreateNew,
                       FileAccess.ReadWrite, FileShare.None))
                identity = FileObjectIdentity.ReadSingleStream(created.SafeFileHandle);
            return output.PinForInPlaceEdit(name, identity);
        }

        (bool Saved, int Errors, int Warnings) Save(string destination, bool copy, Action? entered = null)
        {
            cancel.ThrowIfCancellationRequested();
            if (!hold.IsHolding)
                throw new IOException("SolidWorks input was released before the disposable native save.");
            var options = swSaveAsOptions_e.swSaveAsOptions_Silent;
            if (copy)
                options |= swSaveAsOptions_e.swSaveAsOptions_Copy;
            var extension = live.Model.Extension;
            try
            {
                int errors = 0, warnings = 0;
                entered?.Invoke();
                var saved = extension.SaveAs3(destination, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)options, null, null, ref errors, ref warnings);
                return (saved, errors, warnings);
            }
            finally { ComObjects.Release(extension); }
        }
    }

    private static void RequireSaved((bool Saved, int Errors, int Warnings) reply)
    {
        if (!reply.Saved || reply.Errors != 0 || reply.Warnings != 0)
            throw new IOException($"SolidWorks reported diagnostic SaveAs errors {reply.Errors}, warnings {reply.Warnings}.");
    }

    private static string RequireSaveSetFixturePath(string fixtureInstance, string path, bool assembly)
    {
        const string prefix = "e3saveset";
        if (fixtureInstance.Length != prefix.Length + 14 || !fixtureInstance.StartsWith(prefix, StringComparison.Ordinal) ||
            !fixtureInstance[prefix.Length..].All(char.IsAsciiHexDigit))
            throw new IOException("This action requires an isolated first-save acceptance instance.");
        var output = Path.Combine(@"C:\SwAgentSpikes", fixtureInstance + "-output");
        var directory = Path.GetDirectoryName(path);
        var leaf = Path.GetFileName(path);
        if (directory is null ||
            (assembly ? !ClosedStepPlan.IsAssemblyLeaf(leaf) : !ClosedStepPlan.IsPartLeaf(leaf)) ||
            !(PathIdentity.Comparer.Equals(directory, output) ||
                !assembly && PathIdentity.Comparer.Equals(directory, Path.Combine(output, "failure"))) ||
            !PathIdentity.Comparer.Equals(path, WritePreflight.ResolveDeclaredPath(path, "Disposable first-save fixture")))
            throw new IOException("The exact native path must be in this pinned first-save fixture folder.");
        return directory;
    }

}
#endif
