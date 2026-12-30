using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Timing;
using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

internal static class AgentAssemblyCreate
{
    internal sealed record Input(string Path, WriteFileState Disk, AgentDocumentState? Live);

    internal static AgentWritePlan Inspect(AgentWriteRequest request, AttachedInstance instance, DataRoot data,
        string revision, CancellationToken cancel)
    {
        const string route = AgentWritePlan.CreateAssembly;
        if (request.Effect != "edits-open-document" || request.OutputFolder is not null ||
            request.ActiveConfiguration is not null || request.ExpectedState is not null)
            throw AgentWritePreflight.Block(route, "Assembly creation requires an in-memory edit and inherits the template configuration.");
        var app = (ISldWorks)instance.App;
        var rawTemplate = app.GetDocumentTemplate((int)swDocumentTypes_e.swDocASSEMBLY, "", 0, 0, 0);
        if (!File.Exists(rawTemplate) || !Path.GetExtension(rawTemplate).Equals(".asmdot", StringComparison.OrdinalIgnoreCase))
            throw AgentWritePreflight.Block(route, "Configure an available default SolidWorks assembly template.");
        var template = WritePreflight.ResolveDeclaredPath(rawTemplate, "Default assembly template");
        var inputs = InspectInputs(request.Targets, instance, data, route, cancel);
        var options = AgentWritePreflight.Wire;
        return new(request, route, revision, false, "retain-artifacts", null, null, null, new JsonObject
        {
            ["template"] = template,
            ["templateState"] = JsonSerializer.SerializeToNode(LivePartWritePreflight.ReadFile(template), options),
            ["componentInputs"] = JsonSerializer.SerializeToNode(inputs, options),
        });
    }

    internal static Input[] InspectInputs(IEnumerable<string> targets, AttachedInstance instance, DataRoot data,
        string route, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        var inventory = AgentDocuments.Inventory(app);
        var paths = new HashSet<string>(PathIdentity.Comparer);
        var files = new HashSet<WriteFileIdentity>();
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var privateRoot = WritePreflight.Resolve(data.Root);
        var inputs = new List<Input>();
        foreach (var target in targets)
        {
            cancel.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(target) || !ClosedStepPlan.IsPartLeaf(Path.GetFileName(target)))
                throw AgentWritePreflight.Block(route, $"'{target}' must be the path to a saved native part.");
            var path = WritePreflight.ResolveDeclaredPath(target, "Component input");
            if (!paths.Add(path) || WritePreflight.Contains(privateRoot, path))
                throw AgentWritePreflight.Block(route, $"'{path}' is duplicated or inside private worker data.");
            var live = inventory.SingleOrDefault(item => PathIdentity.Comparer.Equals(item.Path, path));
            var stem = Path.GetFileNameWithoutExtension(path);
            if (!stems.Add(stem) || inventory.Any(item => item != live && (Alias(item.Path, stem) || Alias(item.Title, stem))))
                throw AgentWritePreflight.Block(route, $"'{path}' shares an ambiguous SolidWorks title.");
            if (live is null)
            {
                var workingDirectory = app.GetCurrentWorkingDirectory();
                try { WritePreflight.RequireClosedIndependentPart(app, path); }
                finally { RestoreWorkingDirectory(app, workingDirectory); }
            }
            else if (live.Type != (int)swDocumentTypes_e.swDocPART)
                throw AgentWritePreflight.Block(route, $"'{path}' does not resolve to a saved part.");
            var disk = LivePartWritePreflight.ReadFile(path);
            if (!files.Add(disk.Identity))
                throw AgentWritePreflight.Block(route, $"'{path}' aliases a previously declared part file.");
            inputs.Add(new(path, disk, live));
        }

        var closed = inputs.Where(input => input.Live is null).Select(input => input.Path).ToArray();
        if (closed.Length != 0)
            WritePreflight.RequireOtherSessionsClear(instance, closed, output: null, cancel, inspectOutputFiles: false);
        return [.. inputs];
    }

    internal static Input[] Inputs(AgentWritePlan plan) =>
        plan.Evidence["componentInputs"]?.Deserialize<Input[]>(AgentWritePreflight.Wire) ??
        throw new IOException("The assembly plan lacks its observed component inputs.");

    internal static void OpenInput(ISldWorks app, Input input, UiDocumentScope ui, ICollection<UiDocument> opened,
        Action<JobFinding> report, Action<UiDocument, AgentDocumentState>? recordState = null)
    {
        var before = ui.Inventory(app);
        var workingDirectory = app.GetCurrentWorkingDirectory();
        int errors = 0, warnings = 0;
        ModelDoc2? raw = null;
        try
        {
            raw = app.OpenDoc6(input.Path, (int)swDocumentTypes_e.swDocPART,
                (int)(swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly),
                "", ref errors, ref warnings);
            if (raw is not ModelDoc2 model || model is not PartDoc || !PathIdentity.Comparer.Equals(model.GetPathName(), input.Path))
                throw new IOException($"SolidWorks did not return the exact declared part '{input.Path}' ({errors}/{warnings}).");
            var identity = ui.Identify(model);
            if (before.Any(item => item.Identity == identity.Identity))
                throw new IOException($"Opening '{input.Path}' returned a pre-existing part.");
            opened.Add(identity);
            report(new("componentInputOpened", input.Path, "SolidWorks returned a newly opened saved component input."));
            recordState?.Invoke(identity, AgentDocuments.Observe(app, model));
            if (!before.Append(identity).ToHashSet().SetEquals(ui.Inventory(app)))
                throw new IOException($"Opening '{input.Path}' did not establish exactly one worker-opened part.");
            if (errors != 0 || warnings != 0 || !model.IsOpenedReadOnly() || model.GetSaveFlag())
                throw new IOException($"The worker-opened input '{input.Path}' was not an unchanged read-only part ({errors}/{warnings}).");
        }
        finally
        {
            ComObjects.Release(raw);
            RestoreWorkingDirectory(app, workingDirectory);
        }
    }

    internal static void RestoreWorkingDirectory(ISldWorks app, string original)
    {
        if (!PathIdentity.Comparer.Equals(original, app.GetCurrentWorkingDirectory()) &&
            (string.IsNullOrEmpty(original) || !app.SetCurrentWorkingDirectory(original) ||
             !PathIdentity.Comparer.Equals(original, app.GetCurrentWorkingDirectory())))
            throw new IOException("The original SolidWorks working directory could not be restored after inspecting the component input.");
    }

    internal static void RequireInputDisk(Input input)
    {
        if (LivePartWritePreflight.ReadFile(input.Path) != input.Disk)
            throw new IOException($"The identity or saved bytes of input '{input.Path}' changed during assembly creation.");
    }

    internal static bool HasSingleConfiguration(ModelDoc2 model, string? expected) =>
        expected is not null && ComObjects.AsStrings(model.GetConfigurationNames()) is [var config] && config == expected;

    internal static void RequireSingleConfiguration(ModelDoc2 model, string? expected)
    {
        if (!HasSingleConfiguration(model, expected))
            throw new IOException("Isolated assembly creation requires the default template's single active configuration.");
    }

    internal static void CloseUntouchedUnsupportedTemplate(ISldWorks app, UiDocumentScope identities, ModelDoc2 model,
        UiDocument created, AgentDocumentState initial, Action requireHolding, Action requirePreserved,
        CancellationToken cancel)
    {
        requireHolding();
        requirePreserved();
        if (model is not AssemblyDoc || created.Path.Length != 0 || WindowChanged() ||
            initial is not { Visible: true, Path.Length: 0, Dirty: false } ||
            HasSingleConfiguration(model, initial.Configuration))
            throw new IOException("The unsupported template did not leave an exact clean assembly that could be closed safely.");
        AgentDocuments.RequireNoIncomingReferences(app, model, identities, [], cancel);
        var before = identities.Inventory(app);
        CreatedPartWrite.ResolveCloseTitle(before, created);
        if (WindowChanged())
            throw new IOException("The exact created assembly changed during unsupported-template reconciliation.");
        requireHolding();
        app.CloseDoc(created.Title);
        if (!before.Where(item => item != created).ToHashSet().SetEquals(identities.Inventory(app)))
            throw new IOException("SolidWorks did not verify closure of only the untouched assembly.");
        requirePreserved();

        bool WindowChanged() => identities.Active(app) != created || identities.Identify(model) != created ||
            AgentDocuments.Observe(app, model) != initial;
    }

    internal static HashSet<string> ReadDeclaredOccurrences(ModelDoc2 model, Input[] inputs, UiDocumentScope ui,
        CancellationToken cancel, IReadOnlyDictionary<string, Guid>? expected = null)
    {
        var permitted = inputs.Select(item => item.Path).ToHashSet(PathIdentity.Comparer);
        var paths = new HashSet<string>(PathIdentity.Comparer);
        foreach (var occurrence in AgentAssemblyReferences.Read((AssemblyDoc)model, ui, cancel))
        {
            if (occurrence.Virtual || !permitted.Contains(occurrence.Path) ||
                expected is not null && (!expected.TryGetValue(occurrence.Path, out var identity) || occurrence.Model != identity))
                throw new IOException($"Component '{occurrence.Name}' is outside the declared saved part inputs.");
            paths.Add(occurrence.Path);
        }
        return paths;
    }

    internal static void PresentInputs(ISldWorks app, UiDocumentScope ui, UiDocument assembly,
        List<UiDocument> opened, HashSet<string> used, Action requireHolding, Action<JobFinding> report)
    {
        foreach (var input in opened.ToArray())
        {
            requireHolding();
            var inventory = ui.Inventory(app);
            using var owned = AgentDocuments.Resolve(app, input.Path);
            if (ui.Identify(owned.Model) != input || ui.Active(app) != assembly ||
                owned.State.Dirty || !owned.Model.IsOpenedReadOnly())
                throw new IOException($"The worker-opened input '{input.Path}' can no longer be presented safely.");
            if (used.Contains(input.Path))
            {
                owned.Model.Visible = false;
                if (owned.Model.Visible || ui.Active(app) != assembly || !inventory.ToHashSet().SetEquals(ui.Inventory(app)))
                    throw new IOException($"The assembly did not preserve its exact loaded input '{input.Path}' when hiding its window.");
                report(new("componentInputRetained", input.Path, "The created assembly uses this worker-opened read-only part."));
                continue;
            }
            AgentDocuments.RequireNoIncomingReferences(app, owned.Model, ui, [], CancellationToken.None);
            CreatedPartWrite.ResolveCloseTitle(inventory, input);
            requireHolding();
            app.CloseDoc(input.Title);
            if (ui.Active(app) != assembly || !inventory.Where(item => item != input).ToHashSet().SetEquals(ui.Inventory(app)))
                throw new IOException($"SolidWorks did not close only the unused worker-opened input '{input.Path}'.");
            opened.Remove(input);
        }
    }

    internal static void ReconcileFailedInputs(ISldWorks app, UiDocumentScope ui, UiDocument? retainedAssembly,
        UiDocument? originalActive, List<UiDocument> opened, IReadOnlyDictionary<Guid, AgentDocumentState> openedStates,
        Input[] inputs, Func<bool> isHolding, Action<JobFinding> report)
    {
        foreach (var input in opened.ToArray())
        {
            try
            {
                if (!isHolding())
                    throw new IOException("The input hold ended before the component could be reconciled.");
                var expected = openedStates.GetValueOrDefault(input.Identity) ??
                    throw new IOException("The original component state was not observed.");
                using var live = AgentDocuments.Resolve(app, expected.DocumentRef);
                if (ui.Identify(live.Model) != input || live.State != expected with { Visible = live.State.Visible } ||
                    live.State.Dirty || !live.Model.IsOpenedReadOnly())
                    throw new IOException("The exact original read-only component state was not retained.");
                RequireInputDisk(inputs.Single(declared => PathIdentity.Comparer.Equals(declared.Path, input.Path)));
                if (retainedAssembly is { } assembly)
                {
                    using var retained = AgentDocuments.Resolve(app, "doc:" + assembly.Title);
                    if (ui.Identify(retained.Model) != assembly || retained.Model is not AssemblyDoc)
                        throw new IOException("The retained assembly identity changed.");
                    var used = ReadDeclaredOccurrences(retained.Model, inputs, ui, CancellationToken.None);
                    if (used.Contains(input.Path))
                    {
                        var one = new List<UiDocument> { input };
                        PresentInputs(app, ui, assembly, one, used, RequireHold, report);
                        continue;
                    }
                }

                AgentDocuments.RequireNoIncomingReferences(app, live.Model, ui, [], CancellationToken.None);
                var before = ui.Inventory(app);
                CreatedPartWrite.ResolveCloseTitle(before, input);
                RequireHold();
                app.CloseDoc(input.Title);
                if (!before.Where(item => item != input).ToHashSet().SetEquals(ui.Inventory(app)))
                    throw new IOException("SolidWorks did not verify the exact component close.");
                opened.Remove(input);
                report(new("componentInputClosed", input.Path, "Closed the unchanged, unreferenced worker-opened input."));
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                report(new("componentInputRetained", input.Path, error.Message));
            }
        }

        if (retainedAssembly is null && opened.Count == 0 && originalActive is { } previous && ui.Active(app) != previous)
        {
            var current = ui.Inventory(app);
            CreatedPartWrite.ResolveCloseTitle(current, previous);
            RequireHold();
            int error = 0;
            var activated = app.ActivateDoc3(previous.Title, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref error);
            try
            {
                if (activated is not ModelDoc2 model || ui.Identify(model) != previous || ui.Active(app) != previous ||
                    !current.ToHashSet().SetEquals(ui.Inventory(app)))
                    throw new IOException($"The original active window could not be restored ({error}).");
            }
            finally { ComObjects.Release(activated); }
        }

        void RequireHold()
        {
            if (!isHolding())
                throw new IOException("The SolidWorks input hold ended during component reconciliation.");
        }
    }

    internal sealed class Bystanders(ReadSessionNotices notices, object?[] models, Dictionary<Guid, string?> content) : IDisposable
    {
        internal static Bystanders Capture(ISldWorks app, UiDocumentScope ui, CancellationToken cancel)
        {
            using var phase = JobMeasurements.PhaseUnlessInPhase("snapshot");
            using var reads = JobCommandScope.Reads();
            var notices = new ReadSessionNotices(app, trackSession: false);
            var models = ComObjects.AsArray(app.GetDocuments());
            try
            {
                var content = new Dictionary<Guid, string?>();
                foreach (var item in models)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (item is not ModelDoc2 model)
                        throw new IOException("A bystander model could not be identified.");
                    var identity = ui.Identify(model);
                    notices.Track(app, model, identity, allModelItems: true, trackPartUi: false);
                    content.Add(identity.Identity, model is AssemblyDoc ? AgentAssemblyReferences.Content(model, cancel) : null);
                }
                return new(notices, models, content);
            }
            catch
            {
                Release(notices, models);
                throw;
            }
        }

        internal void RequireUnchanged(ISldWorks app, UiDocumentScope ui, CancellationToken cancel)
        {
            var current = ComObjects.AsArray(app.GetDocuments());
            try
            {
                foreach (var item in current.OfType<ModelDoc2>())
                {
                    cancel.ThrowIfCancellationRequested();
                    var identity = ui.Identify(item);
                    if (!content.TryGetValue(identity.Identity, out var assemblyContent))
                        continue;
                    // Check the event epoch after the native content walk, which can itself deliver model events.
                    if (assemblyContent is not null && AgentAssemblyReferences.Content(item, cancel) != assemblyContent ||
                        notices.ModelEpoch(identity.Identity) != 0)
                        throw new IOException($"The pre-existing model '{identity.Title}' changed during assembly creation.");
                }
            }
            finally
            {
                foreach (var model in current)
                    ComObjects.Release(model);
            }
        }

        public void Dispose() => Release(notices, models);

        private static void Release(ReadSessionNotices observer, object?[] retained)
        {
            try { observer.Dispose(); }
            finally
            {
                foreach (var model in retained)
                    ComObjects.Release(model);
            }
        }
    }

    private static bool Alias(string pathOrTitle, string stem) =>
        PathIdentity.Comparer.Equals(Path.GetFileNameWithoutExtension(pathOrTitle), stem);
}
