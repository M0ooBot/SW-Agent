using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The preflight of an unrestricted snippet (SPEC/11 §7.2 item 1, §7.4): resolves the declared targets and output folder and
/// applies the hard floor to them, the only scope SW-Agent can check before raw COM runs. It opens and changes nothing.
/// </summary>
internal static class UnrestrictedSnippetPreflight
{
    internal static UnrestrictedSnippetPlan Inspect(UnrestrictedSnippetRequest request, AttachedInstance instance, DataRoot data,
        CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        if (request.Instance != new InstanceRef(instance.Pid, instance.Started))
            throw new IOException("The SolidWorks instance changed. Discover the new attachment first.");
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        cancel.ThrowIfCancellationRequested();
        using var reads = JobCommandScope.Reads(); // everything from here only reads
        var revision = app.RevisionNumber();
        var dataRoot = WritePreflight.Resolve(data.Root);
        var documents = AgentDocuments.Inventory(app);
        List<AgentDocumentState> open = [];
        List<string> closed = [];
        List<string> owned = [];
        foreach (var target in request.Targets)
        {
            cancel.ThrowIfCancellationRequested();
            if (target.StartsWith(AgentDocuments.ReferencePrefix, StringComparison.Ordinal) ||
                target.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
            {
                AgentDocumentState state;
                using (var resolved = AgentDocuments.Resolve(app, target))
                    state = resolved.State;
                if (state.Path.Length != 0)
                    RequireOutsideDataRoot(RequireWindowsDrive(state.Path));
                open.Add(state);
                owned.Add(state.Path.Length != 0 ? state.Path : "doc:" + state.Title);
                continue;
            }

            var path = WritePreflight.ResolveDeclaredPath(RequireWindowsDrive(target), "Target");
            RequireOutsideDataRoot(path);
            var matches = documents.Where(document => document.Path.Length != 0 && PathIdentity.Comparer.Equals(document.Path, path)).ToArray();
            if (matches.Length > 1)
                throw new IOException($"'{target}' identifies {matches.Length} open documents. Supply a documentRef from sw_describe_document.");
            if (matches.Length == 1)
                open.Add(matches[0]);
            else if (File.Exists(path))
                closed.Add(path);
            else
                throw new IOException($"Target '{target}' is neither an open document nor an existing file.");
            owned.Add(path);
        }
        if (open.Select(document => document.DocumentRef).Distinct(StringComparer.Ordinal).Count() != open.Count ||
            closed.Distinct(PathIdentity.Comparer).Count() != closed.Count)
            throw new IOException("Two declared targets name the same document. Declare each document once.");

        if (request.OutputFolder is { } output)
        {
            var folder = WritePreflight.ResolveDeclaredPath(RequireWindowsDrive(output), "Output folder");
            if (!Directory.Exists(folder))
                throw SafetyRules.Attach(new IOException($"The output folder '{output}' is not an existing folder."), SafetyRules.ContractOutputFolder);
            if (WritePreflight.Contains(folder, dataRoot) || WritePreflight.Contains(dataRoot, folder))
                throw SafetyRules.Attach(new IOException("The output folder intersects SW-Agent's private data and backups."),
                    SafetyRules.FloorPrivateDataRoot);
        }

        // A target another SolidWorks session holds, or an invisible document nothing visible owns, is never handed to the snippet.
        if (owned.Count != 0)
        {
            var ownership = WriteOwnership.Capture(instance, cancel, classifying: owned);
            foreach (var target in DocumentWritePreflight.Classify(owned, instance.Pid, ownership.Instances, ownership.Problems))
            {
                if (target.State is DocumentWritePreflight.State.Foreign or DocumentWritePreflight.State.ForeignUnloaded)
                    throw SafetyRules.Attach(new IOException($"A declared target is held or referenced by another SolidWorks instance: {target.Display}."),
                        SafetyRules.FloorForeignInstance);
                if (target.State == DocumentWritePreflight.State.Hidden)
                    throw SafetyRules.Attach(new IOException($"{target.Display} is open invisibly without a visible owner, such as a document SW File Manager holds. " +
                        "Open it in SolidWorks or close its owner first."), SafetyRules.FloorForeignHiddenDocument);
            }
        }
        return new(request, revision, [.. open], [.. closed], documents);

        void RequireOutsideDataRoot(string path)
        {
            if (WritePreflight.Contains(dataRoot, path))
                throw SafetyRules.Attach(new IOException($"'{path}' is inside SW-Agent's private data. Use a separate user-owned copy."),
                    SafetyRules.FloorPrivateDataRoot);
        }
    }

    // SolidWorks documents on the WSL file system are never handed to SolidWorks (SPEC/11 §3, floor.wsl-filesystem).
    private static string RequireWindowsDrive(string path)
    {
        var check = WslFileSystem.Check(path, PathCanonicalizer.Windows);
        if (check.Outcome != WslCheckOutcome.NotOnWsl)
            throw SafetyRules.Attach(new IOException(check.Outcome == WslCheckOutcome.OnWsl
                ? $"'{path}' is on the WSL file system, where SolidWorks does not resolve references reliably. Copy the files to a Windows drive."
                : $"SW-Agent could not verify that '{path}' is outside the WSL file system."), SafetyRules.FloorWslFileSystem);
        return path;
    }
}
