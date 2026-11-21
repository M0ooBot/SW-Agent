using System.ComponentModel;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Classifies the declared targets without opening or changing a document.</summary>
internal static class DocumentWritePreflight
{
    internal enum State { Visible, Loaded, Hidden, Untitled, AmbiguousUntitled, Unloaded, Closed, Missing, Foreign, ForeignUnloaded, Unknown }

    internal sealed record Target(string Name, State State, string? Detail = null)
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

    internal static string? Inspect(DocumentWriteInspection request, AttachedInstance instance, CancellationToken cancel)
    {
        if (InteractivePrecheck.FindBusy((ISldWorks)instance.App, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        var ownership = WriteOwnership.Capture(instance, cancel);
        return Refusal(request.Effect, Classify(request.Targets, instance.Pid, ownership.Instances, ownership.Problems),
            request.NewDocument, documentInspection: true);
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
        if (inventory.Documents.Any(doc => doc.Visible && SamePath(doc.Path, name, identities)))
            return new(name, State.Visible);
        var holders = inventory.References.Where(reference => SamePath(reference.Held, name, identities))
            .Select(reference => reference.Holder).Distinct(PathIdentity.Comparer).ToArray();
        if (holders.Length != 0)
            return new(name, State.Loaded, string.Join(", ", holders.Select(holder => $"'{holder}'")));
        if (inventory.Documents.Any(doc => SamePath(doc.Path, name, identities)))
            return new(name, State.Hidden);
        if (inventory.UnloadedReferences.FirstOrDefault(reference => SamePath(reference.Path, name, identities)) is { } unloaded)
            return new(name, State.Unloaded, $"{unloaded.State} component of '{unloaded.Holder}'");
        return null;
    }

    internal static string? Refusal(string effect, IReadOnlyList<Target> targets, string? newDocument = null,
        bool documentInspection = false, bool closedTargetsOnly = false)
    {
        var live = targets.Any(target => target.Live);
        var list = string.Join(", ", targets.Select(target => target.Display));
        if (closedTargetsOnly && targets.Any(target => target.Live ||
            target.State is State.Unloaded or State.Foreign or State.ForeignUnloaded))
            return $"This package requires closed file targets. Close each target or its owning document first. Observed targets: {list}.";
        if (targets.Any(target => target.State == State.Foreign))
            return $"A declared target is held by another SolidWorks instance. Observed targets: {list}.";
        if (targets.Any(target => target.State == State.ForeignUnloaded))
            return $"Another SolidWorks instance references a declared target. Observed targets: {list}.";
        if (live && targets.Any(target => target.State is State.Closed or State.Unloaded))
            return $"The request mixes live documents and file targets. Submit separate requests for {list}.";
        if ((live || effect == "edits-open-document" || targets.Any(target => target.Name.StartsWith("doc:", StringComparison.Ordinal))) &&
            targets.Any(target => !target.Live))
            return $"The request requires an unambiguous live target for each declared document. Observed targets: {list}.";
        if (documentInspection && targets.Any(target => target.State == State.Unknown))
            return $"Document ownership is incomplete. Observed targets: {list}.";
        if (targets.Any(target => target.State == State.Hidden))
            return $"Live document ownership is incomplete for {list}. Select a visible document or a component loaded by a visible parent.";
        if (newDocument is not null)
            return $"Visible {newDocument} creation needs a verified route that closes only the created document on restore.";
        if (!live)
            return null;
        if (effect == "writes-new-files")
            return targets.Any(target => target.State == State.Untitled)
                ? $"First save for {list} needs a verified identity remap and an undo round trip that restores the original untitled live state and destination disk state."
                : $"Live export from {list} needs a verified route that exports the current geometry while preserving the source path, disk contents, and save flag.";

        return $"Live write to {list} needs a verified backup route that preserves the document's identity, references, save flag, and live edits, plus a restore round trip for distinct live and disk states.";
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
