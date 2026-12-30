using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Files;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Processes;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>A read-only snapshot of SolidWorks document ownership on the worker STA.</summary>
internal sealed class WriteOwnership
{
    internal sealed record UnloadedReference(string Path, string Holder, string State);

    internal sealed record Inventory(int Pid, DateTimeOffset Started, OpenDocument[] Documents, string[] DirtyDocuments,
        (string Held, string Holder)[] References, UnloadedReference[] UnloadedReferences, bool StudyScoped = false,
        OpenDocument[]? StandaloneUntitledParts = null);

    internal sealed record Peer(int Pid, DateTimeOffset? Started, bool Registered, bool MayBind, string? Problem);

    internal WriteOwnership(Inventory[] inventories, string[] problems, int[] problemPids)
    {
        Instances = inventories;
        Problems = problems;
        ProblemPids = problemPids;
    }

    internal Inventory[] Instances { get; }
    internal string[] Problems { get; }

    /// <summary>The process of each of <see cref="Problems"/>: another SolidWorks process whose documents could not be inspected.</summary>
    internal int[] ProblemPids { get; }

    /// <remarks>
    /// Pass <c>classifying</c> only when the result is used for nothing but <c>DocumentWritePreflight.Classify</c> of these targets:
    /// the attached session's component walk is then skipped if every target is open visibly, and that inventory's references and
    /// unloaded references are empty.
    /// </remarks>
    internal static WriteOwnership Capture(AttachedInstance attached, CancellationToken cancel, bool includeAttached = true,
        bool observeUntitledParts = false, IReadOnlyList<string>? classifying = null)
    {
        var selection = attached.Selection?.Current ?? InstanceSelection.None;
        var scopePath = attached.Selection?.StudyPeerScopePath;
        var scope = ReadScope(scopePath);
        var before = Roster(selection, scope?.Instance);
        if (!before.Any(peer => peer.Pid == attached.Pid && peer.Started == attached.Started && peer.Registered && peer.MayBind))
            throw new IOException($"The attached SolidWorks process (PID {attached.Pid}, started {attached.Started:O}) could not be confirmed in the Running Object Table.");

        var inventories = new List<Inventory>();
        var problems = new List<string>();
        var problemPids = new List<int>();
        foreach (var peer in before)
        {
            cancel.ThrowIfCancellationRequested();
            if (peer.Pid == attached.Pid)
            {
                if (includeAttached)
                    inventories.Add(Read((ISldWorks)attached.App, attached.Pid, attached.Started, observeUntitledParts, classifying));
                continue;
            }
            if (scope is not null && IsScopedPeer(peer, selection, scope.Instance))
            {
                try
                {
                    inventories.Add(ReadScoped(scope));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    problems.Add($"SolidWorks PID {peer.Pid}: private study ownership could not be inspected ({error.Message}).");
                    problemPids.Add(peer.Pid);
                }
                continue;
            }
            if (!peer.MayBind || peer.Started is not { } started)
            {
                problems.Add($"SolidWorks PID {peer.Pid}: {peer.Problem}. Document ownership could not be inspected.");
                problemPids.Add(peer.Pid);
                continue;
            }
            object? bound = null;
            try
            {
                if (InteractivePrecheck.FindOpenFailureDialog(peer.Pid) is { } dialog)
                    throw new IOException(dialog);
                bound = RunningObjectTable.TryBind(peer.Pid);
                if (bound is not ISldWorks app || app.GetProcessID() != peer.Pid ||
                    ProcessScan.StartTimeOf(peer.Pid) != started)
                    throw new IOException("the ROT binding no longer identifies the observed process generation");
                if (!app.StartupProcessCompleted)
                    throw new IOException("the process has not finished starting");
                inventories.Add(Read(app, peer.Pid, started));
            }
            catch (Exception error) when (error is COMException or InvalidComObjectException or InvalidCastException or
                ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception)
            {
                problems.Add($"SolidWorks PID {peer.Pid}, started {started:O}: document ownership could not be inspected ({error.Message}).");
                problemPids.Add(peer.Pid);
            }
            finally
            {
                ComObjects.Release(bound);
            }
        }

        if (!ReferenceEquals(selection, attached.Selection?.Current ?? InstanceSelection.None) ||
            !Roster(selection, scope?.Instance).SequenceEqual(before) || !SameScope(scope, ReadScope(scopePath)))
            throw new IOException("The SolidWorks process generations or ROT registrations changed during ownership inspection.");
        return new([.. inventories], [.. problems], [.. problemPids]);
    }

    internal bool Matches(WriteOwnership other) => Problems.SequenceEqual(other.Problems) &&
        Instances.Length == other.Instances.Length && Instances.Zip(other.Instances).All(pair =>
            pair.First.Pid == pair.Second.Pid && pair.First.Started == pair.Second.Started && pair.First.StudyScoped == pair.Second.StudyScoped &&
            pair.First.Documents.SequenceEqual(pair.Second.Documents) && pair.First.References.SequenceEqual(pair.Second.References) &&
            (pair.First.StandaloneUntitledParts ?? []).SequenceEqual(pair.Second.StandaloneUntitledParts ?? []) &&
            pair.First.UnloadedReferences.SequenceEqual(pair.Second.UnloadedReferences));

    private static StudyPeerScope? ReadScope(string? path)
    {
        if (path is null)
            return null;
        try { return StudyPeerScope.Read(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static bool SameScope(StudyPeerScope? first, StudyPeerScope? second) =>
        first?.Instance == second?.Instance && (first is null || first.Files.SequenceEqual(second!.Files));

    internal static bool IsScopedPeer(Peer peer, InstanceSelection selection, InstanceRef generation) =>
        !peer.Registered && peer.Pid == generation.Pid && peer.Started == generation.Start && selection.Excluded.Contains(generation);

    internal static Inventory ReadScoped(StudyPeerScope scope)
    {
        var documents = scope.Files.Select(file =>
        {
            var identity = FileObjectIdentity.Read(file.Path);
            if (identity != new FileObjectIdentity(file.Identity.Volume, file.Identity.Low, file.Identity.High))
                throw new IOException($"The study file identity changed at '{file.Path}'.");
            return new OpenDocument(file.Path, Path.GetFileName(file.Path), Visible: false);
        }).OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
        // These are a conservative superset of the study's open documents. Its worker independently
        // verifies the complete native graph before opening and after resolving the assembly.
        return new(scope.Instance.Pid, scope.Instance.Start, documents, [], [], [], StudyScoped: true);
    }

    internal static Inventory Read(ISldWorks app, int pid, DateTimeOffset started, bool observeUntitledParts = false,
        IReadOnlyList<string>? classifying = null)
    {
        using var reads = JobCommandScope.Reads();
        var host = new SldWorksHiddenDocHost(app, pid, started);
        var count = app.GetDocumentCount();
        var dirty = new List<string>();
        var unloaded = new List<UnloadedReference>();
        var untitled = new List<OpenDocument>();
        var documents = host.OpenDocuments((row, model) =>
            {
                if (row.Path.Length != 0 && model.GetSaveFlag())
                    dirty.Add(row.Path);
                if (observeUntitledParts && row is { Path.Length: 0, Visible: true } && model is PartDoc)
                {
                    var extension = model.Extension;
                    try
                    {
                        if (extension.ListExternalFileReferencesCount() == 0 &&
                            ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length == 0)
                            untitled.Add(row);
                    }
                    finally { ComObjects.Release(extension); }
                }
            }).OrderBy(row => row.Path, StringComparer.Ordinal)
            .ThenBy(row => row.Title, StringComparer.Ordinal).ThenBy(row => row.Visible).ToArray();
        var walk = observeUntitledParts || classifying is null || DocumentWritePreflight.NeedsReferences(classifying, documents);
        var references = !walk ? [] : host.ReferencedByVisibleDocuments((component, holder) =>
            {
                var state = (swComponentSuppressionState_e)component.GetSuppression2() switch
                {
                    swComponentSuppressionState_e.swComponentSuppressed => "suppressed",
                    swComponentSuppressionState_e.swComponentLightweight or
                        swComponentSuppressionState_e.swComponentFullyLightweight => "lightweight",
                    _ => null,
                };
                // For an unloaded component this is the as-saved path. It can establish a
                // conflict, while a non-match cannot exclude unresolved or redirected references.
                if (state is not null && component.GetPathName() is { } path && Path.IsPathFullyQualified(path))
                    unloaded.Add(new(path, holder, state));
            }).OrderBy(row => row.Held, StringComparer.Ordinal)
            .ThenBy(row => row.Holder, StringComparer.Ordinal).ToArray();
        if (count != documents.Length || app.GetDocumentCount() != count)
            throw new IOException($"The open document inventory could not be confirmed for SolidWorks PID {pid}.");
        return new(pid, started, documents, [.. dirty.Order(StringComparer.Ordinal)], references,
            [.. unloaded.OrderBy(row => row.Path, StringComparer.Ordinal).ThenBy(row => row.Holder, StringComparer.Ordinal)
                .ThenBy(row => row.State, StringComparer.Ordinal)],
            StandaloneUntitledParts: observeUntitledParts
                ? [.. untitled.Where(part => IsUnambiguousUntitledPart(part, documents, references))
                    .OrderBy(part => part.Title, StringComparer.Ordinal)]
                : null);
    }

    internal static bool IsUnambiguousUntitledPart(OpenDocument candidate, OpenDocument[] documents,
        (string Held, string Holder)[] references)
    {
        var alias = Path.GetFileNameWithoutExtension(candidate.Title);
        return candidate is { Path.Length: 0, Visible: true } && !string.IsNullOrWhiteSpace(alias) &&
            documents.Count(row => MatchesAlias(row.Title) || MatchesAlias(row.Path)) == 1 &&
            !references.Any(row => MatchesAlias(row.Holder) || MatchesAlias(row.Held));

        bool MatchesAlias(string path) =>
            string.Equals(Path.GetFileNameWithoutExtension(path), alias, StringComparison.OrdinalIgnoreCase);
    }

    private static Peer[] Roster(InstanceSelection selection, InstanceRef? study) =>
        Classify(ProcessScan.InSession(InstanceScanner.ProcessName),
            RunningObjectTable.SolidWorksEntries().Select(entry => entry.Pid).ToHashSet(), selection, study);

    internal static Peer[] Classify(IReadOnlyList<ProcessFacts> processes, IReadOnlySet<int> registered, InstanceSelection selection,
        InstanceRef? study = null)
    {
        var byPid = processes.ToDictionary(process => process.Pid);
        var peers = new List<Peer>(Math.Max(byPid.Count, registered.Count));
        foreach (var pid in byPid.Keys.Concat(registered).Distinct().Order())
        {
            var process = byPid.GetValueOrDefault(pid);
            var started = process?.Start;
            if (selection.AllowedOnly is { } allowed &&
                (started is not { } known || !allowed.Contains(new(pid, known)) &&
                    !(study is { } owned && owned == new InstanceRef(pid, known) && selection.Excluded.Contains(owned))))
                continue;
            var visible = registered.Contains(pid);
            var issue = started is null ? "the process generation could not be established" :
                !selection.Admits(pid, started) ? "the instance is owned by another slot" :
                visible ? null :
                process?.Elevation is TokenElevation.Elevated or TokenElevation.AccessDenied ? "the process is elevated or its token is inaccessible and has no visible ROT entry" :
                "the process has no visible ROT entry";
            peers.Add(new(pid, started, visible, issue is null, issue));
        }
        return [.. peers];
    }
}
