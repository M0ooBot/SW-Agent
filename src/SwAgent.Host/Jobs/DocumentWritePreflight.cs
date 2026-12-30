using System.ComponentModel;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Classifies the declared targets without opening or changing a document.</summary>
internal static class DocumentWritePreflight
{
    internal enum State { Visible, Loaded, Hidden, Untitled, AmbiguousUntitled, Unloaded, Closed, Missing, Foreign, ForeignUnloaded, Unknown }

    internal sealed record Target(string Name, State State, string? Detail = null, string? SavedPath = null)
    {
        internal bool Live => State is State.Visible or State.Loaded or State.Hidden or State.Untitled;
        internal string Display => $"'{Name}' ({State switch
        {
            State.Visible => "visible open document",
            State.Loaded => "loaded by " + Detail,
            State.Hidden => "open without a verified owner",
            State.Untitled => "open untitled document",
            State.AmbiguousUntitled => "multiple matching untitled documents",
            State.Unloaded => Detail,
            State.Closed => "closed file",
            State.Foreign => Detail,
            State.ForeignUnloaded => Detail,
            State.Unknown => Detail,
            _ => "missing",
        }})";
    }

    /// <summary>A refusal and the safety rule it carries, when it is classified (SPEC/11 §2.2).</summary>
    /// <param name="Message">What the agent is told.</param>
    /// <param name="RuleId">The classified rule, or null.</param>
    internal sealed record Refused(string Message, string? RuleId)
    {
        /// <summary>The refusal as the exception the write preflights throw.</summary>
        internal IOException ToException() => RuleId is null ? new(Message) : SafetyRules.Attach(new IOException(Message), RuleId);
    }

    internal static Refused? Inspect(DocumentWriteInspection request, AttachedInstance instance, CancellationToken cancel)
    {
        if (InteractivePrecheck.FindBusy((ISldWorks)instance.App, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        var ownership = WriteOwnership.Capture(instance, cancel);
        return ClassifyAndRefuse(request.Effect, request.Targets, instance, ownership,
            request.NewDocument, documentInspection: true);
    }

    internal static Refused? ClassifyAndRefuse(string effect, IReadOnlyList<string> names, AttachedInstance instance,
        WriteOwnership ownership, string? newDocument = null, bool documentInspection = false, bool closedTargetsOnly = false)
    {
        var inventory = ownership.Instances.Single(value => value.Pid == instance.Pid);
        var targets = Classify(names, instance.Pid, ownership.Instances, ownership.Problems);
        var host = new SldWorksHiddenDocHost((ISldWorks)instance.App, instance.Pid, instance.Started);
        return Refuse(effect, targets, newDocument, documentInspection, closedTargetsOnly,
            () => DirtyAssemblyComponents(targets, inventory, host.LoadedAssemblyComponents),
            () => DescribeReferencingDocuments(targets, inventory));
    }

    internal static Target[] Classify(IReadOnlyList<string> targets, int attachedPid,
        IReadOnlyList<WriteOwnership.Inventory> inventories, IReadOnlyList<string> problems)
    {
        var identities = new Dictionary<string, FileObjectIdentity?>(PathIdentity.Comparer);
        var inventory = inventories.Single(value => value.Pid == attachedPid);
        return targets.Select(name => Classify(name, inventory, inventories, problems, identities)).ToArray();
    }

    private static Target Classify(string name, WriteOwnership.Inventory inventory,
        IReadOnlyList<WriteOwnership.Inventory> inventories, IReadOnlyList<string> problems,
        Dictionary<string, FileObjectIdentity?> identities)
    {
        if (name.StartsWith("doc:", StringComparison.OrdinalIgnoreCase))
        {
            var matches = inventory.Documents.Where(doc => doc.Path.Length == 0 &&
                string.Equals(doc.Title, name[4..], StringComparison.OrdinalIgnoreCase)).ToArray();
            return new(name, matches.Length switch
            {
                0 => State.Missing,
                1 => matches[0].Visible ? State.Untitled : State.Hidden,
                _ => State.AmbiguousUntitled,
            });
        }

        try
        {
            foreach (var peer in inventories.Where(value => value.Pid != inventory.Pid))
            {
                if (Match(name, peer, identities) is not { } foreign)
                    continue;
                if (foreign.State == State.Unloaded)
                    return new(name, State.ForeignUnloaded, $"as-saved reference to a {foreign.Detail} in SolidWorks PID {peer.Pid}");
                return new(name, State.Foreign, $"held by SolidWorks PID {peer.Pid}: {foreign.Display}");
            }
            if (Match(name, inventory, identities) is { } attached)
                return attached;
            if (problems.Count != 0)
                return new(name, State.Unknown, $"ownership could not be established. {string.Join(" ", problems)}");
            return new(name, File.Exists(name) ? State.Closed : State.Missing);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new(name, State.Unknown, $"physical identity could not be established. {error.Message}");
        }
    }

    private static Target? Match(string name, WriteOwnership.Inventory inventory,
        Dictionary<string, FileObjectIdentity?> identities)
    {
        var visiblePath = VisiblePath(name, inventory.Documents, identities);
        if (visiblePath is not null)
            return new(name, State.Visible, SavedPath: visiblePath);
        var references = inventory.References.Where(reference => SamePath(reference.Held, name, identities)).ToArray();
        if (references.Length != 0)
            return new(name, State.Loaded, string.Join(", ", references.Select(reference => reference.Holder)
                .Distinct(PathIdentity.Comparer).Select(holder => $"'{holder}'")), references[0].Held);
        if (inventory.Documents.Any(doc => SamePath(doc.Path, name, identities)))
            return new(name, State.Hidden);
        if (inventory.UnloadedReferences.FirstOrDefault(reference => SamePath(reference.Path, name, identities)) is { } unloaded)
            return new(name, State.Unloaded, $"{unloaded.State} component of '{unloaded.Holder}'");
        return null;
    }

    private static string? VisiblePath(string name, OpenDocument[] documents, Dictionary<string, FileObjectIdentity?> identities) =>
        documents.Where(doc => doc.Visible).Select(doc => doc.Path).FirstOrDefault(path => SamePath(path, name, identities));

    /// <summary>
    /// False when classifying these targets cannot read the attached session's references: each is an untitled document name
    /// (classified from the open documents alone) or the path of a document open visibly (found before any reference).
    /// </summary>
    internal static bool NeedsReferences(IReadOnlyList<string> targets, OpenDocument[] documents)
    {
        var identities = new Dictionary<string, FileObjectIdentity?>(PathIdentity.Comparer);
        try
        {
            return targets.Any(name => !name.StartsWith("doc:", StringComparison.OrdinalIgnoreCase) &&
                VisiblePath(name, documents, identities) is null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return true;
        }
    }

    internal static string? Refusal(string effect, IReadOnlyList<Target> targets, string? newDocument = null,
        bool documentInspection = false, bool closedTargetsOnly = false, Func<string?>? dirtyAssemblyComponents = null,
        Func<string[]>? referencingDocuments = null) =>
        Refuse(effect, targets, newDocument, documentInspection, closedTargetsOnly, dirtyAssemblyComponents, referencingDocuments)?.Message;

    internal static Refused? Refuse(string effect, IReadOnlyList<Target> targets, string? newDocument = null,
        bool documentInspection = false, bool closedTargetsOnly = false, Func<string?>? dirtyAssemblyComponents = null,
        Func<string[]>? referencingDocuments = null)
    {
        var live = targets.Any(target => target.Live);
        var list = string.Join(", ", targets.Select(target => target.Display));
        if (closedTargetsOnly && targets.Any(target => target.Live ||
            target.State is State.Unloaded or State.Foreign or State.ForeignUnloaded))
            return new($"This package requires closed file targets. Close each target or its owning document first. Observed targets: {list}.", null);
        if (targets.Any(target => target.State == State.Foreign))
            return new($"A declared target is held by another SolidWorks instance. Observed targets: {list}.", SafetyRules.FloorForeignInstance);
        if (targets.Any(target => target.State == State.ForeignUnloaded))
            return new($"Another SolidWorks instance references a declared target. Observed targets: {list}.", SafetyRules.FloorForeignInstance);
        if (live && targets.Any(target => target.State is State.Closed or State.Unloaded))
            return new($"The request mixes live documents and file targets. Submit separate requests for {list}.", null);
        if ((live || effect == "edits-open-document" || targets.Any(target => target.Name.StartsWith("doc:", StringComparison.Ordinal))) &&
            targets.Any(target => !target.Live))
            return new($"The request requires an unambiguous live target for each declared document. Observed targets: {list}.", null);
        if (documentInspection && targets.Any(target => target.State == State.Unknown))
            return new($"Document ownership is incomplete. Observed targets: {list}.", null);
        if (targets.Any(target => target.State == State.Hidden))
            return new($"Live document ownership is incomplete for {list}. Select a visible document or a component loaded by a visible parent.",
                SafetyRules.FloorForeignHiddenDocument);
        if (newDocument is not null)
            return new($"Visible {newDocument} creation needs a verified route that closes only the created document on restore.", null);
        if (!live)
            return null;
        if (effect == "writes-new-files")
            return new(targets.Any(target => target.State == State.Untitled)
                ? $"First save for {list} needs a verified identity remap and an undo round trip that restores the original untitled live state and destination disk state."
                : $"Live export from {list} needs a verified route that exports the current geometry while preserving the source path, disk contents, and save flag.", null);
        if (effect == "modifies-models" && dirtyAssemblyComponents?.Invoke() is { } dirty)
            return new(dirty, SafetyRules.FloorSaveWritesBystanders);

        var missingRoute = $"Live write to {list} needs a verified backup route that preserves the document's identity, references, save flag, and live edits, plus a restore round trip for distinct live and disk states.";
        if (referencingDocuments is null)
            return new(missingRoute, null);

        string[] parents;
        try { parents = referencingDocuments(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new($"{missingRoute} Referencing document identities could not be verified.", null);
        }
        return new(parents.Length == 0 ? missingRoute :
            $"{missingRoute} Referencing documents outside the declared targets: {string.Join(", ", parents)}. Their live and disk states must be preserved if a restore would close or reload them.", null);
    }

    internal static string[] DescribeReferencingDocuments(IReadOnlyList<Target> targets, WriteOwnership.Inventory inventory)
    {
        var identities = new Dictionary<string, FileObjectIdentity?>(PathIdentity.Comparer);
        var savedTargets = targets.Select(target => target.SavedPath).OfType<string>().ToArray();
        var untitledTargets = targets.Where(target => target.State == State.Untitled)
            .Select(target => target.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parents = inventory.References.Where(reference =>
                savedTargets.Any(path => SamePath(reference.Held, path, identities)))
            .Select(reference => reference.Holder)
            .Distinct(PathIdentity.Comparer);
        var observed = new List<string>();
        foreach (var parent in parents)
        {
            if (!Path.IsPathFullyQualified(parent))
            {
                if (parent.Length != 0 && !untitledTargets.Contains("doc:" + parent))
                    observed.Add($"'{parent}' (untitled)");
                continue;
            }

            if (savedTargets.Any(path => SamePath(parent, path, identities)))
                continue;
            var dirty = inventory.DirtyDocuments.Any(path => SamePath(path, parent, identities));
            observed.Add(dirty ? $"'{parent}' (save flag set)" : $"'{parent}'");
        }
        return [.. observed];
    }

    internal static string? DirtyAssemblyComponents(IReadOnlyList<Target> targets, WriteOwnership.Inventory inventory,
        Func<string, IReadOnlyList<string>> loadedAssemblyComponents)
    {
        if (inventory.DirtyDocuments.Length == 0)
            return null;
        var identities = new Dictionary<string, FileObjectIdentity?>(PathIdentity.Comparer);
        var declared = targets.Select(target => target.SavedPath).OfType<string>().ToArray();
        var findings = new List<string>();
        foreach (var target in targets)
        {
            if (target.SavedPath is not { } assembly ||
                !string.Equals(Path.GetExtension(assembly), ".sldasm", StringComparison.OrdinalIgnoreCase))
                continue;
            var components = target.State == State.Visible
                ? inventory.References.Where(reference => SamePath(reference.Holder, assembly, identities))
                    .Select(reference => reference.Held).ToArray()
                : loadedAssemblyComponents(assembly);
            var dirty = inventory.DirtyDocuments.Where(path => components.Any(component => SamePath(component, path, identities)) &&
                !declared.Any(source => SamePath(source, path, identities))).Distinct(PathIdentity.Comparer).ToArray();
            if (dirty.Length != 0)
                findings.Add($"'{target.Name}' has dirty loaded components outside the declared targets: {string.Join(", ", dirty.Select(path => $"'{path}'"))}.");
        }
        return findings.Count == 0 ? null : $"Assembly save refused. {string.Join(" ", findings)}";
    }

    private static bool SamePath(string path, string target, Dictionary<string, FileObjectIdentity?> identities) =>
        PathTranslator.TryToWindows(path, CallerInfo.Windows, out var normalized, out _) &&
        (PathIdentity.Comparer.Equals(normalized, target) ||
            (Identity(target, identities) is { } expected && Identity(normalized!, identities) == expected));

    private static FileObjectIdentity? Identity(string path, Dictionary<string, FileObjectIdentity?> identities)
    {
        if (identities.TryGetValue(path, out var identity))
            return identity;
        identity = File.Exists(path) ? FileObjectIdentity.Read(WritePreflight.Resolve(path)) : null;
        identities.Add(path, identity);
        return identity;
    }
}
