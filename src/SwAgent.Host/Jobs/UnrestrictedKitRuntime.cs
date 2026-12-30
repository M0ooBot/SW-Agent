using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Interop;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The Kit of an unrestricted snippet (SPEC/11 §7.2 item 3): <c>Kit.Read</c> as in other snippets, and the Kit write boundaries
/// with grants scoped to the declared targets and the output folder, so an agent can still use checked saves. Each grant checks
/// its scope before it touches SolidWorks and checks the result after: a save leaves the target clean and its file written (or,
/// after a refused save, the file written and reported as a copy while SolidWorks still shows the document unsaved), an
/// export or first save writes a new file in the output folder. A call outside the scope throws, with the floor rule it would
/// break, and the snippet's raw code is unaffected.
/// </summary>
internal sealed class UnrestrictedKitRuntime(JobKitRuntime read, ISldWorks app, UnrestrictedSnippetPlan plan, WorkerJournal journal,
    Func<bool> holding, Action<JobFinding> report, CancellationToken cancel)
    : IAgentNativeSaveRuntime, ILivePartSaveRuntime, IDocumentExportRuntime, IModelBatchRuntime, IFirstSavePartRuntime
{
    private readonly HashSet<string> _batched = new(StringComparer.Ordinal);
    private readonly List<(string Title, JournaledPartBatch Batch)> _batches = [];

    public ISldWorks App => read.App;

    public CancellationToken Cancel => read.Cancel;

    public CallerContext Caller => read.Caller;

    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> reader)
    {
        using var write = JobCommandScope.Write(); // a hidden open and close
        return read.WithHidden(path, reader);
    }

    public bool TryWithLoadedComponent<T>(SwPath path, Func<ModelDoc2, T> reader, [MaybeNullWhen(false)] out T result) =>
        ((IKitRuntime)read).TryWithLoadedComponent(path, reader, out result);

    /// <summary><c>Kit.Docs.SaveNativePart</c>: a checked save of a declared open target to its own path.</summary>
    public void Save(ModelDoc2 document)
    {
        using var phase = JobMeasurements.Phase("save");
        using var write = JobCommandScope.Write();
        ArgumentNullException.ThrowIfNull(document);
        var state = Declared(AgentDocuments.Observe(app, document), "Kit.Docs.SaveNativePart");
        CheckedSave(document, state);
    }

    /// <summary><c>Kit.Docs.SaveOpenPart</c>: the same for a declared open target named by path.</summary>
    public void SaveOpenPart(SwPath source)
    {
        using var phase = JobMeasurements.Phase("save");
        using var write = JobCommandScope.Write();
        ArgumentNullException.ThrowIfNull(source);
        var path = WritePreflight.Resolve(source.WindowsPath);
        var state = plan.OpenTargets.FirstOrDefault(target => target.Path.Length != 0 && PathIdentity.Comparer.Equals(target.Path, path))
            ?? throw Refuse($"Kit.Docs.SaveOpenPart saves only a declared open target, and '{path}' is not one. Declare it in targets.",
                SafetyRules.FloorSaveWritesBystanders);
        using var document = AgentDocuments.Resolve(app, state.DocumentRef);
        CheckedSave(document.Model, document.State);
    }

    /// <summary><c>Kit.Docs.Export</c>: a declared target written as a new file in the output folder.</summary>
    public void Export(SwPath source, SwPath destination)
    {
        using var phase = JobMeasurements.Phase("save");
        using var write = JobCommandScope.Write();
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        var path = WritePreflight.Resolve(source.WindowsPath);
        var output = NewOutput(destination, "Kit.Docs.Export");
        var open = plan.OpenTargets.FirstOrDefault(target => target.Path.Length != 0 && PathIdentity.Comparer.Equals(target.Path, path));
        if (open is null && !plan.ClosedTargets.Contains(path, PathIdentity.Comparer))
            throw Refuse($"Kit.Docs.Export exports only a declared target, and '{path}' is not one. Declare it in targets.", SafetyRules.FloorReadSaved);
        RequireHolding();
        if (open is not null)
        {
            using var document = AgentDocuments.Resolve(app, open.DocumentRef);
            SaveCopy(document.Model, output);
        }
        else
            read.WithHidden(SwPath.From(path, CallerContext.Windows), model =>
            {
                SaveCopy(model, output);
                return true;
            });
        report(new("kitExport", output, $"Exported {path} and checked the new file."));
    }

    /// <summary><c>Kit.Batch(model)</c>: one journaled batch per declared open target, rebuilt once at the end.</summary>
    public IDisposable BeginBatch(ModelDoc2 document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var state = Declared(AgentDocuments.Observe(app, document), "Kit.Batch");
        if (!_batched.Add(state.DocumentRef))
            throw new InvalidOperationException($"'{state.Title}' already had its batch in this snippet.");
        RequireHolding();
        var batch = JournaledPartBatch.BeginInMemoryEdit(app, document, state.Title, journal,
            () => Declared(AgentDocuments.Observe(app, document), "Kit.Batch"), RequireHolding, issues =>
            {
                foreach (var issue in issues)
                    report(new("rebuildWarning", state.Title, $"{issue.Feature} ({issue.Type}): {issue.Code}"));
            }, cancel);
        _batches.Add((state.Title, batch));
        return batch;
    }

    /// <summary>
    /// Restores what a batch the snippet never disposed still holds: graphics, the tree and <c>CommandInProgress</c>, which
    /// would otherwise stay on in the user's SolidWorks until another worker replayed the journal. Never throws over the
    /// snippet's own outcome.
    /// </summary>
    internal void CloseBatches()
    {
        foreach (var (title, batch) in _batches)
        {
            try
            {
                if (batch.Abandon())
                    report(new("batchLeftOpen", title, "The snippet did not dispose Kit.Batch: SW-Agent restored its settings without rebuilding."));
            }
#pragma warning disable CA1031 // Reported; the journal keeps what did not restore.
            catch (Exception error)
#pragma warning restore CA1031
            {
                report(new("batchLeftOpen", title, "The snippet did not dispose Kit.Batch, and not every setting was restored: " + error.Message));
            }
        }
        _batches.Clear();
    }

    /// <summary><c>Kit.Docs.FirstSaveOpenPart</c>: a declared untitled target saved to a new path in the output folder.</summary>
    public void FirstSaveOpenPart(string untitledTitle, SwPath destination)
    {
        using var phase = JobMeasurements.Phase("save");
        using var write = JobCommandScope.Write();
        ArgumentException.ThrowIfNullOrWhiteSpace(untitledTitle);
        ArgumentNullException.ThrowIfNull(destination);
        var state = plan.OpenTargets.FirstOrDefault(target => target.Path.Length == 0 &&
                string.Equals(target.Title, untitledTitle, StringComparison.OrdinalIgnoreCase))
            ?? throw Refuse($"Kit.Docs.FirstSaveOpenPart saves only a declared untitled target, and '{untitledTitle}' is not one. Declare it as doc:{untitledTitle}.",
                SafetyRules.FloorSaveWritesBystanders);
        var output = NewOutput(destination, "Kit.Docs.FirstSaveOpenPart");
        var expected = state.Type switch
        {
            (int)swDocumentTypes_e.swDocASSEMBLY => ".SLDASM",
            (int)swDocumentTypes_e.swDocDRAWING => ".SLDDRW",
            _ => ".SLDPRT",
        };
        if (!string.Equals(Path.GetExtension(output), expected, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"A first save of '{state.Title}' needs a {expected} file name.", nameof(destination));
        RequireHolding();
        using var document = AgentDocuments.Resolve(app, state.DocumentRef);
        var extension = document.Model.Extension;
        try
        {
            int errors = 0, warnings = 0;
            var saved = extension.SaveAs3(output, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref errors, ref warnings);
            if (!saved || errors != 0 || !File.Exists(output) ||
                !PathIdentity.Comparer.Equals(WritePreflight.Resolve(document.Model.GetPathName() ?? ""), output) || document.Model.GetSaveFlag())
                throw new IOException(string.Create(CultureInfo.InvariantCulture,
                    $"The first save of '{state.Title}' to '{output}' did not check out (saved {saved}, errors {errors}, warnings {warnings})."));
        }
        finally { ComObjects.Release(extension); }
        report(new("kitFirstSave", output, $"Saved {state.Title} to its first path and checked it."));
    }

    private AgentDocumentState Declared(AgentDocumentState state, string call) =>
        plan.OpenTargets.Any(target => target.DocumentRef == state.DocumentRef)
            ? state
            : throw Refuse($"{call} works only on a declared target in an unrestricted snippet, and '{(state.Path.Length != 0 ? state.Path : state.Title)}' is not one. Declare it in targets.",
                SafetyRules.FloorSaveWritesBystanders);

    // A save to the document's own path, checked on the document and its file: SolidWorks can report success for a save it did not do.
    private void CheckedSave(ModelDoc2 model, AgentDocumentState state)
    {
        if (state.Path.Length == 0)
            throw new InvalidOperationException($"'{state.Title}' has never been saved. Use Kit.Docs.FirstSaveOpenPart.");
        RequireHolding();
        var written = File.GetLastWriteTimeUtc(state.Path);
        int errors = 0, warnings = 0;
        var copies = new List<string>();
        bool saved;
        // Listening for this one save only, so that no earlier notice can stand for it.
        var listening = ListenForCopies(model, copies);
        try { saved = model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings); }
        finally { StopListening(listening); }
        var after = File.GetLastWriteTimeUtc(state.Path);
        var changed = after != written;
        // A missing file reads as the year 1601, and a restored one as older: neither is a write.
        var newer = File.Exists(state.Path) && after > written;
        var unsaved = model.GetSaveFlag();
        // SolidWorks can write a part's file, report the save as a copy and leave the save flag set; a refused save is the known
        // cause (docs/spikes/16-save-veto-state.md), which is not checked here. A newer write time and that notice for the own
        // path then stand for the flag. Parts only: the state was not seen in saves of assemblies and drawings.
        var shownUnsaved = unsaved && newer && state.Type == (int)swDocumentTypes_e.swDocPART && ReportedOwnPath(copies, state.Path);
        if (!saved || errors != 0 || (unsaved && !shownUnsaved) || (state.Dirty && !changed))
            throw new IOException(string.Create(CultureInfo.InvariantCulture,
                $"The save of '{state.Path}' did not check out (saved {saved}, errors {errors}, warnings {warnings}, still unsaved {unsaved}). The file {(newer ? "was written" : "was not written: it has no newer write time")}."));
        report(new("kitSave", state.Path, shownUnsaved
            ? "Saved a declared target and checked that its file was written, but SolidWorks still shows the document as unsaved: it reported the save as a copy, as it can after a refused save. This shows that the file was written, not that nothing is unsaved. The mark goes away when SolidWorks is restarted, which is for the user to decide, after saving other open work; anything changed after this save is lost."
            : "Saved a declared target to its own path and checked the document and file."));
    }

    // swFileSaveTypes_e.swFileSaveAsCopy.
    private const int CopySave = 3;

    // The files this document's saves report as copies, until StopListening. SolidWorks raises the notice by a call it waits
    // for, before Save3 returns; one that came later would not count, and the save would fail as any that leaves the flag set.
    // Null where the document cannot be listened to, which also leaves the flag to decide.
    private static IDisposable? ListenForCopies(ModelDoc2 model, List<string> files)
    {
        if (SolidWorksEvents.DocumentInterface(model) is not { } events)
            return null;
        Func<int, string, int> saved = (type, file) =>
        {
            if (type == CopySave)
                lock (files)
                    files.Add(file);
            return 0;
        };
        try { return SolidWorksEvents.Subscribe(model, events, [("FileSavePostNotify", saved)]); }
        catch (Exception error) when (error is InvalidOperationException or COMException or ArgumentException or InvalidCastException) { return null; }
    }

    private static void StopListening(IDisposable? listening)
    {
        try { listening?.Dispose(); }
#pragma warning disable CA1031 // A failed release must neither fail a good save nor replace what the save itself said or threw.
        catch (Exception) { }
#pragma warning restore CA1031
    }

    private static bool ReportedOwnPath(List<string> files, string path)
    {
        var names = new UnrestrictedSnippetAct.FileNames();
        lock (files)
            return files.Any(file => names.Same(path, file));
    }

    private static void SaveCopy(ModelDoc2 model, string output)
    {
        var extension = model.Extension;
        try
        {
            int errors = 0, warnings = 0;
            const swSaveAsOptions_e options = swSaveAsOptions_e.swSaveAsOptions_Copy | swSaveAsOptions_e.swSaveAsOptions_Silent;
            var saved = extension.SaveAs3(output, 0, (int)options, null, null, ref errors, ref warnings);
            if (!saved || errors != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
                throw new IOException(string.Create(CultureInfo.InvariantCulture,
                    $"The export to '{output}' did not check out (saved {saved}, errors {errors}, warnings {warnings})."));
        }
        finally { ComObjects.Release(extension); }
    }

    // A new file directly in, or below, the declared output folder.
    private string NewOutput(SwPath destination, string call)
    {
        var folder = plan.Request.OutputFolder
            ?? throw Refuse($"{call} writes only into the declared outputFolder, and the request declared none.", SafetyRules.ContractOutputFolder);
        var output = WritePreflight.Resolve(destination.WindowsPath);
        var parent = Path.GetDirectoryName(output) ?? "";
        if (!PathIdentity.Comparer.Equals(parent, folder) && !WritePreflight.Contains(folder, parent))
            throw Refuse($"{call} writes only into the declared outputFolder '{folder}', not '{output}'.", SafetyRules.ContractOutputFolder);
        if (File.Exists(output) || Directory.Exists(output))
            throw Refuse($"'{output}' already exists, and {call} never replaces a file in an unrestricted snippet.", SafetyRules.FloorOverwriteUndeclared);
        return output;
    }

    private void RequireHolding()
    {
        cancel.ThrowIfCancellationRequested();
        if (!holding())
            throw new IOException("SolidWorks input was released, so the Kit write did not run.");
    }

    private static IOException Refuse(string message, string rule) => SafetyRules.Attach(new IOException(message), rule);
}
