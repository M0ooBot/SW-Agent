using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Measures a setup-free capture candidate. Only the measured two-part native profile is accepted.</summary>
internal static class StudyCaptureEligibility
{
    internal static JsonObject Inspect(AttachedInstance instance, string requestedSource, string requestedRun, CancellationToken cancel)
        => Observe(instance, requestedSource, requestedRun, snapshot => new JsonObject
        {
            ["eligible"] = true,
            ["plan"] = JsonNode.Parse(snapshot.Plan.ToPayload().GetRawText()),
            ["planSha256"] = snapshot.Plan.ComputeHash(),
        }, cancel);

    internal static T Observe<T>(AttachedInstance instance, string requestedSource, string requestedRun,
        Func<Source, T> action, CancellationToken cancel)
    {
        var source = LocalPath(requestedSource);
        var runPath = LocalPath(requestedRun);
        if (!string.Equals(Path.GetExtension(source), ".sldasm", StringComparison.OrdinalIgnoreCase) || !File.Exists(source))
            throw new IOException("Capture requires a saved, visible native assembly.");
        var runParent = Path.GetDirectoryName(runPath);
        if (runParent is null || !Directory.Exists(runParent) || Path.Exists(runPath))
            throw new IOException("Capture requires a fresh run folder below an existing local NTFS directory.");
        using var outputParent = OutputDirectory.Pin(runParent, FileObjectIdentity.ReadDirectory(runParent));
        var leaf = Path.GetFileName(runPath);
        if (leaf.Length is < 1 or > 128 || leaf.EndsWith('.') || leaf.EndsWith(' ') ||
            !leaf.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            throw new IOException("The fresh run folder name must contain letters, digits, hyphens or underscores.");

        var app = (ISldWorks)instance.App;
        if (!StepRevisionQualification.AllowsCapability(app.RevisionNumber(), StudyCaptureActRequest.Capability))
            throw new IOException("Native study capture is qualified on SolidWorks 2026 SP1.1 (34.1.1).");
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        using var reads = new CadReads();
        var parent = reads.Keep(app.GetOpenDocumentByName(source) as ModelDoc2);
        if (parent is not AssemblyDoc assembly || !parent.Visible ||
            !PathIdentity.Comparer.Equals(parent.GetPathName(), source))
            throw new IOException("The concrete assembly must be open, resolved and visible.");
        using var ui = new UiDocumentScope();
        var inventory = ui.Inventory(app).ToHashSet();
        var active = ui.Active(app);
        if (inventory.Count != 3 || active != ui.Identify(parent))
            throw new IOException("The qualified profile requires an active assembly and exactly its two loaded parts.");

        var components = ComObjects.AsArray(assembly.GetComponents(false));
        reads.KeepAll(components);
        if (components is not [Component2 left, Component2 right] || left.IsFixed() == right.IsFixed())
            throw new IOException("The qualified profile requires exactly two resolved native parts, one fixed and one floating.");
        var children = new[] { Child(left), Child(right) }.OrderBy(item => item.Path, PathIdentity.Comparer).ToArray();
        string[] sourcePaths = [source, children[0].Path, children[1].Path];
        if (sourcePaths.Distinct(PathIdentity.Comparer).Count() != 3 || !inventory.Select(item => item.Path).ToHashSet(PathIdentity.Comparer).SetEquals(sourcePaths))
            throw new IOException("A referenced part aliases another input or is outside the exact open inventory.");
        RequireGraph(app, sourcePaths, cancel);

        WritePreflight.RequireOtherSessionsClear(instance, sourcePaths, runPath, cancel, inspectOutputFiles: false);
        ModelDoc2[] models = [parent, children[0].Model, children[1].Model];
        var windowStates = models.Select(model => new UiDocumentState(UiSelection.Capture(ui, model), model.Visible)).ToArray();
        using var originals = FileWriteObservation.Arm(sourcePaths, cancel);
        originals.CaptureBaseline(cancel);
        const long maxInputBytes = 128L * 1024 * 1024;
        if (sourcePaths.Any(path => new FileInfo(path).Length is <= 0 or > maxInputBytes))
            throw new IOException("The qualified capture profile allows native inputs up to 128 MiB each.");
        var states = sourcePaths.Select(FileFingerprint.Read).ToArray();
        if (states.Select(state => state.Identity).Distinct().Count() != 3)
            throw new IOException("Two assembly inputs alias the same native file identity.");
        var parentState = LoadedAssemblyRestoreEvidence.ReadParent(parent, source, cancel);
        const string measuredDimension = LoadedAssemblyRestoreEvidence.Dimension;
        using var first = LivePartState.Capture(children[0].Model, measuredDimension, cancel, compareStrict: true);
        using var second = LivePartState.Capture(children[1].Model, measuredDimension, cancel, compareStrict: true);
        var mate = LoadedAssemblyMateEvidence.Read(parent, children[0].Path, first.Metres, children[1].Path, second.Metres);
        if (!first.Dirty && !second.Dirty)
            throw new IOException("This candidate measures capture of an assembly with at least one dirty resolved part.");
        RequireUnchanged();
        outputParent.RequireCurrent();
        if (outputParent.Find(leaf) is not null)
            throw new IOException("The requested run folder became occupied during preflight.");

        var instanceRef = new InstanceRef(instance.Pid, instance.Started);
        var plan = new StudyCaptureInspection(instanceRef, runPath, StepOutputInventory.Wire(outputParent.Identity),
            [new StudyCaptureInput(source, parentState.Disk, parentState.Dirty, parentState.Stamp, parentState.ContentSha256),
                PartEvidence(0, first), PartEvidence(1, second)],
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(mate))));
        return action(new(plan, outputParent, app, parent, children, states, [first, second], mate, ui, RequireUnchanged));

        void RequireUnchanged()
        {
            using var firstAfter = LivePartState.Capture(children[0].Model, measuredDimension, cancel, compareStrict: true);
            using var secondAfter = LivePartState.Capture(children[1].Model, measuredDimension, cancel, compareStrict: true);
            if (!sourcePaths.Select(FileFingerprint.Read).SequenceEqual(states) ||
                !ui.Inventory(app).ToHashSet().SetEquals(inventory) || ui.Active(app) != active ||
                !models.Zip(windowStates).All(pair => pair.First.Visible == pair.Second.Visible &&
                    pair.Second.Selection.Matches(ui, UiSelection.Capture(ui, pair.First), pair.First)) ||
                !first.SameLiveState(firstAfter, (PartDoc)children[0].Model) ||
                !second.SameLiveState(secondAfter, (PartDoc)children[1].Model) ||
                LoadedAssemblyRestoreEvidence.ReadParent(parent, source, cancel) != parentState ||
                LoadedAssemblyMateEvidence.Read(parent, children[0].Path, first.Metres, children[1].Path, second.Metres) != mate ||
                originals.Verify(cancel).Count != 0)
                throw new IOException("Original files, live assembly state or open document inventory changed during capture.");
        }

        StudyCaptureInput PartEvidence(int index, LivePartState state)
        {
            var file = states[index + 1];
            return new(children[index].Path, new(StepOutputInventory.Wire(file.Identity), file.Length, file.Sha256),
                state.Dirty, state.Stamp, state.NativeContentSha256());
        }

        ChildSource Child(Component2 component)
        {
            cancel.ThrowIfCancellationRequested();
            if (component.IsVirtual || component.GetSuppression() != (int)swComponentSuppressionState_e.swComponentFullyResolved ||
                reads.Keep(component.GetModelDoc2() as ModelDoc2) is not { } model || model is not PartDoc)
                throw new IOException("The qualified assembly profile excludes virtual, suppressed, lightweight or nested components.");
            var path = LocalPath(component.GetPathName());
            if (!ClosedStepPlan.IsPartLeaf(Path.GetFileName(path)) || !File.Exists(path) ||
                !PathIdentity.Comparer.Equals(model.GetPathName(), path))
                throw new IOException("The resolved component does not match a distinct saved native part.");
            return new(path, model, component.Name2);
        }
    }

    internal static void RequireGraph(ISldWorks app, string[] paths, CancellationToken cancel)
    {
        // Check the direct edges before following them. An unsupported or broken root
        // cannot send the worker through an arbitrary dependency graph.
        cancel.ThrowIfCancellationRequested();
        var comparer = PathIdentity.Comparer;
        if (!ClosedPartReferenceGraph.ReadDirect(app, paths[0]).ToHashSet(comparer).SetEquals(paths.Skip(1)) ||
            paths.Skip(1).Any(path => ClosedPartReferenceGraph.ReadDirect(app, path).Length != 0))
            throw new IOException("The assembly does not resolve to its exact two standalone native parts.");
        var graph = ClosedPartReferenceGraph.Inspect(app, paths[0], cancel);
        if (graph.Count != 3 || !graph.Select(node => node.Path).ToHashSet(comparer).SetEquals(paths) ||
            !graph[0].References.ToHashSet(comparer).SetEquals(paths.Skip(1)) ||
            graph.Skip(1).Any(node => node.References.Length != 0))
            throw new IOException("The direct and transitive assembly dependency closures differ.");
    }

    internal sealed record ChildSource(string Path, ModelDoc2 Model, string ComponentName);

    internal sealed record Source(StudyCaptureInspection Plan, OutputDirectory OutputParent, ISldWorks App,
        ModelDoc2 Parent, ChildSource[] Children, FileFingerprint[] Saved, LivePartState[] Live,
        LoadedAssemblyMateEvidence.MateState Mate, UiDocumentScope Ui,
        Action RequireUnchanged);

    private static string LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || path.AsSpan(2).Contains(':') ||
            !string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal))
            throw new IOException("Capture paths must be canonical, drive-qualified Windows paths.");
        return WritePreflight.ResolveDeclaredPath(path, "Study capture path");
    }

    private sealed class CadReads : IDisposable
    {
        private readonly List<object> _items = [];

        internal T? Keep<T>(T? item) where T : class
        {
            if (item is not null)
                _items.Add(item);
            return item;
        }

        internal void KeepAll(IEnumerable<object?> items) => _items.AddRange(items.OfType<object>());

        public void Dispose()
        {
            for (var index = _items.Count - 1; index >= 0; index--)
                ComObjects.Release(_items[index]);
        }
    }
}
