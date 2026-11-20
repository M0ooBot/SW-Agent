using System.ComponentModel;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Processes;

namespace SwAgent.Host.Jobs;

/// <summary>A read-only snapshot of SolidWorks document ownership on the worker STA.</summary>
internal sealed class WriteOwnership
{
    internal sealed record UnloadedReference(string Path, string Holder, string State);

    internal sealed record Inventory(int Pid, DateTimeOffset Started, OpenDocument[] Documents, string[] DirtyDocuments,
        (string Held, string Holder)[] References, UnloadedReference[] UnloadedReferences);

    internal sealed record Peer(int Pid, DateTimeOffset? Started, bool Registered, bool MayBind, string? Problem);

    private WriteOwnership(Inventory[] inventories, string[] problems)
    {
        Instances = inventories;
        Problems = problems;
    }

    internal Inventory[] Instances { get; }
    internal string[] Problems { get; }

    internal static WriteOwnership Capture(AttachedInstance attached, CancellationToken cancel, bool includeAttached = true)
    {
        var selection = attached.Selection?.Current ?? InstanceSelection.None;
        var before = Roster(selection);
        if (!before.Any(peer => peer.Pid == attached.Pid && peer.Started == attached.Started && peer.Registered && peer.MayBind))
            throw new IOException($"The attached SolidWorks process (PID {attached.Pid}, started {attached.Started:O}) could not be confirmed in the Running Object Table.");

        var inventories = new List<Inventory>();
        var problems = new List<string>();
        foreach (var peer in before)
        {
            cancel.ThrowIfCancellationRequested();
            if (peer.Pid == attached.Pid)
            {
                if (includeAttached)
                    inventories.Add(Read((ISldWorks)attached.App, attached.Pid, attached.Started));
                continue;
            }
            if (!peer.MayBind || peer.Started is not { } started)
            {
                problems.Add($"SolidWorks PID {peer.Pid}: {peer.Problem}. Document ownership could not be inspected.");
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
            }
            finally
            {
                ComObjects.Release(bound);
            }
        }

        if (!ReferenceEquals(selection, attached.Selection?.Current ?? InstanceSelection.None) ||
            !Roster(selection).SequenceEqual(before))
            throw new IOException("The SolidWorks process generations or ROT registrations changed during ownership inspection.");
        return new([.. inventories], [.. problems]);
    }

    internal bool Matches(WriteOwnership other) => Problems.SequenceEqual(other.Problems) &&
        Instances.Length == other.Instances.Length && Instances.Zip(other.Instances).All(pair =>
            pair.First.Pid == pair.Second.Pid && pair.First.Started == pair.Second.Started &&
            pair.First.Documents.SequenceEqual(pair.Second.Documents) && pair.First.References.SequenceEqual(pair.Second.References) &&
            pair.First.UnloadedReferences.SequenceEqual(pair.Second.UnloadedReferences));

    private static Inventory Read(ISldWorks app, int pid, DateTimeOffset started)
    {
        var host = new SldWorksHiddenDocHost(app, pid, started);
        var count = app.GetDocumentCount();
        var dirty = new List<string>();
        var unloaded = new List<UnloadedReference>();
        var documents = host.OpenDocuments((row, model) =>
            {
                if (row.Path.Length != 0 && model.GetSaveFlag())
                    dirty.Add(row.Path);
            }).OrderBy(row => row.Path, StringComparer.Ordinal)
            .ThenBy(row => row.Title, StringComparer.Ordinal).ThenBy(row => row.Visible).ToArray();
        var references = host.ReferencedByVisibleDocuments((component, holder) =>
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
                .ThenBy(row => row.State, StringComparer.Ordinal)]);
    }

    private static Peer[] Roster(InstanceSelection selection) =>
        Classify(ProcessScan.InSession(InstanceScanner.ProcessName),
            RunningObjectTable.SolidWorksEntries().Select(entry => entry.Pid).ToHashSet(), selection);

    internal static Peer[] Classify(IReadOnlyList<ProcessFacts> processes, IReadOnlySet<int> registered, InstanceSelection selection)
    {
        var byPid = processes.ToDictionary(process => process.Pid);
        var peers = new List<Peer>(Math.Max(byPid.Count, registered.Count));
        foreach (var pid in byPid.Keys.Concat(registered).Distinct().Order())
        {
            var process = byPid.GetValueOrDefault(pid);
            var started = process?.Start;
            if (selection.AllowedOnly is { } allowed &&
                (started is not { } known || !allowed.Contains(new(pid, known))))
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
