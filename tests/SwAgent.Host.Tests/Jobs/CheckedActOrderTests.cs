using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Core.Safety;
using SwAgent.Core.Timing;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Tests.Journal;
using SwAgent.Host.Tests.Support;
using SwAgent.Win32.Files;
using Xunit;
using Environment = System.Environment;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/12: where each route repeats the whole preflight. The act runs against a stand-in SolidWorks; the recheck itself and the
/// Acting boundary are recorded, with the backups that exist at that moment.
/// </summary>
public sealed partial class CheckedActRecheckTests
{
    [Theory]
    [InlineData("live-edit", "disk+checkpoint")]
    [InlineData("live-edit-untitled", "checkpoint")]
    [InlineData("live-save", "checkpoint")]
    [InlineData("first-save", "checkpoint")]
    [InlineData("first-save-unverified", "unverified")]
    [InlineData("export-live", "checkpoint")]
    [InlineData("export-closed", "")]
    [InlineData("closed-edit", "")]
    [InlineData("create-part", "")]
    [InlineData("create-assembly", "")]
    [InlineData("export-batch", "")]
    [InlineData("export-loaded", "")]
    [InlineData("live-edit-referenced", "disk+checkpoint")]
    [InlineData("live-edit-disk-backup", "disk")]
    [InlineData("live-save-disk-backup", "")]
    public Task The_full_recheck_follows_the_last_backup_and_precedes_acting(string route, string backups) => OnSta(() =>
    {
        using var act = new ActHarness(route);

        var ended = act.Run(stopAtRecheck: true);

        Assert.True(ended is Reached, ended.ToString());
        Assert.Equal([$"recheck [{backups}]"], act.Events);
    });

    [Theory]
    [InlineData("live-edit")]
    [InlineData("create-part")]
    public Task Acting_follows_a_passed_recheck(string route) => OnSta(() =>
    {
        using var act = new ActHarness(route);

        act.Run(stopAtRecheck: false);

        Assert.Collection(act.Events,
            item => Assert.StartsWith("recheck", item, StringComparison.Ordinal),
            item => Assert.Equal("acting", item));
    });

    [Theory]
    [InlineData("assembly-edit")]
#if DEBUG
    [InlineData("heavy-fixture")]
#endif
    public Task A_route_without_a_later_recheck_rechecks_before_anything_else(string route) => OnSta(() =>
    {
        using var act = new ActHarness(route);

        act.Run(stopAtRecheck: true);

        Assert.Equal(["recheck [no backup folder]"], act.Events);
    });

    [Fact]
    public Task A_target_that_drifted_is_refused_before_any_backup() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit");
        act.Part.Drift("stamp");

        var error = act.Run(stopAtRecheck: true);

        Assert.Equal(SafetyRules.PlumbingScopeDrift, SafetyRules.RuleOf(error));
        Assert.Empty(act.Events);
        Assert.False(Directory.Exists(act.BackupDirectory));
    });

    [Fact]
    public Task The_early_target_check_is_timed_as_a_recheck() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit");
        act.Part.Drift("stamp");
        using var measured = JobMeasurements.Start();

        // The drift ends the act at the early check, before any full recheck.
        act.Run(stopAtRecheck: true);

        Assert.Empty(act.Events);
        Assert.Contains(measured.Phases(), phase => phase.Name == "recheck");
    });

    [Fact]
    public Task A_saved_file_replaced_after_preflight_is_scope_drift() => OnSta(() =>
    {
        using var act = new ActHarness("live-edit");
        var replacement = act.Source + ".new";
        File.WriteAllText(replacement, "another file");
        File.Move(replacement, act.Source, overwrite: true);

        var error = act.Run(stopAtRecheck: true);

        Assert.Equal(SafetyRules.PlumbingScopeDrift, SafetyRules.RuleOf(error));
        Assert.Empty(act.Events);
    });

    private sealed class Reached : Exception;

    private sealed class Holding : IWriteInputHold
    {
        public bool IsHolding => true;
        public bool WasReleasedByUser => false;
    }

    /// <summary>One act of a route, planned over a stand-in part. Construct and run it on one STA thread.</summary>
    private sealed class ActHarness : IDisposable
    {
        private const string ChangeId = "c_00000000000000000000000001";
        private readonly string _root = Directory.CreateTempSubdirectory().FullName;
        private readonly ISldWorks _app;
        private readonly AgentWritePlan _plan;
        private readonly bool _real;
        private readonly WriteCommandFlagTests.Frame? _frame;
        private Part? _activated;
        private readonly DataRoot _data;

        /// <param name="name">The route and its setup.</param>
        /// <param name="bystanders">Other open parts.</param>
        /// <param name="realPreflight">Plan with the real preflight and repeat it in the act.</param>
        /// <param name="component">The "empty-assembly" route with one loaded component.</param>
        /// <param name="withInput">The "empty-assembly" route with one declared input the act opens.</param>
        /// <param name="parameters">The request's parameters.</param>
        /// <param name="events">The application and the parts raise events.</param>
        /// <param name="unlisted">With <paramref name="component"/>: its part is unsaved and missing from the document list.</param>
        /// <param name="virtualComponent">The "empty-assembly" route with one loaded virtual component.</param>
        /// <param name="unsavedComponent">The component's part has unsaved changes from before the plan.</param>
        /// <param name="revision">What SolidWorks says it is.</param>
        /// <param name="unlistedInput">The declared input is missing from the protected files, which the preflight never does.</param>
        internal ActHarness(string name, int bystanders = 0, bool realPreflight = false, bool component = false,
            bool withInput = false, JsonObject? parameters = null, bool unlisted = false, bool unsavedComponent = false, bool events = false, bool virtualComponent = false,
            string revision = "34.0.0", bool unlistedInput = false)
        {
            CheckedActRecheckTests.Part.RaiseEvents = events;
            var assembly = name == "empty-assembly";
            var batch = name == "export-batch-run";
            var exporting = name == "export-run" || batch;
            var saving = name == "first-save-run";
            var creationInput = name == "create-assembly-input";
            _data = new DataRoot(Path.Combine(_root, "data"));
            Directory.CreateDirectory(_data.Root);
            Source = Path.Combine(_root, "source.sldprt");
            File.WriteAllText(Source, "saved part");

            var untitled = name is "live-edit-untitled" or "first-save" or "first-save-unverified" or "first-save-run" or "empty-assembly";
            var open = name is not ("export-batch" or "export-batch-run" or "export-closed" or "closed-edit" or "create-part" or "create-assembly" or
                "create-assembly-input" or "heavy-fixture");
            Part = new Part { Path = untitled ? "" : Source };
            Part.Saving = path =>
            {
                File.WriteAllText(path, "native copy");
                if (path == NativeDestination)
                    Part.Path = path;
            };
            // The document an open referenced part has: a part derived from it, which the live edit leaves as it is.
            var derived = name == "live-edit-referenced" ? new Part() : null;
            var commandInProgress = false;
            for (var index = 0; index < bystanders; index++)
                Open.Add(new Part { Title = "Bystander" + index });
            if (assembly)
            {
                Assembly = new Assembly();
                Target = Assembly.Model;
                if (component)
                {
                    var path = Path.Combine(_root, "component.sldprt");
                    File.WriteAllText(path, "saved component");
                    Component = new AssemblyComponent(new Part { Path = path, Title = "component.sldprt" });
                    if (unsavedComponent)
                        Component.Part.Drift("dirty");
                    Assembly.Components.Add(Component);
                    if (unlisted)
                    {
                        Component.Part.Drift("dirty");
                        Component.Part.Saving = copy => File.WriteAllText(copy, "unlisted copy");
                    }
                    else
                        Open.Add(Component.Part);
                }
            }
            else if (open)
                Target = Part.Model;
            if (virtualComponent)
            {
                Component = new AssemblyComponent(new Part(), "member");
                Assembly!.Components.Add(Component);
                Open.Add(Component.Part);
            }
            if (derived is not null)
                Open.Add(derived);
            _app = AppStandIn(events,
                ("GetDocuments", _ =>
                {
                    Listings++;
                    var parts = Open.Select(part => (object)part.Model);
                    return Target is null ? parts.ToArray() : parts.Prepend(Target).ToArray();
                }),
                ("get_ActiveDoc", _ => _activated?.Model ?? Target),
                ("ActivateDoc3", args =>
                {
                    _activated = Open.Append(Part).Single(part => part.Title == (string)args[0]!);
                    return _activated.Model;
                }),
                ("GetCurrentWorkingDirectory", _ => WorkingDirectory ?? _root),
                // What a verified read asks of the application: the target's dependencies and the windows' visibility.
                ("GetDocumentDependencies2", args => { if ((bool)args[2]!) Searching?.Invoke((string)args[0]!); return null; }), ("VersionHistory", _ => (string[])["34.0.0"]), ("GetDocumentVisible", _ => true),
                ("RevisionNumber", _ => revision),
                ("GetRunningCommandInfo", args =>
                {
                    (args[0], args[1], args[2]) = (NoCommand, "", false);
                    return true;
                }),
                ("SetCurrentWorkingDirectory", args =>
                {
                    Restoring?.Invoke();
                    WorkingDirectory = (string)args[0]!;
                    return true;
                }),
                ("OpenDoc6", args =>
                {
                    var path = (string)args[0]!;
                    var opened = new Part { Path = path, Title = Path.GetFileName(path), ReadOnly = true,
                        Saving = staged => File.WriteAllText(staged, "ISO-10303-21;") };
                    if (exporting)
                        PrivateCopy = opened;
                    else
                        Input = opened;
                    Open.Add(opened);
                    Opening?.Invoke();
                    return opened.Model;
                }),
                ("NewDocument", _ =>
                {
                    Events.Add("newDocument");
                    return Creating?.Invoke() ?? throw new Reached();
                }),
                ("CloseDoc", args =>
                {
                    if (PrivateCopy is { } copy && copy.Title == (string)args[0]!)
                    {
                        Open.Remove(copy);
                        _activated = null;
                    }
                    if (Input is { } input && !InputStaysLoaded && input.Title == (string)args[0]!)
                        Open.Remove(input);
                    Closing?.Invoke();
                    return null;
                }),
                ("get_CommandInProgress", _ => commandInProgress),
                ("set_CommandInProgress", args =>
                {
                    commandInProgress = (bool)args[0]!;
                    Holds += commandInProgress ? 1 : 0;
                    return null;
                }));

            var route = name switch
            {
                "live-edit" or "live-edit-untitled" or "live-edit-referenced" or "live-edit-disk-backup" => AgentWritePlan.LiveEdit,
                "live-save" or "live-save-disk-backup" => AgentWritePlan.LiveSave,
                "first-save" or "first-save-unverified" or "first-save-run" => AgentWritePlan.FirstSave,
                "export-live" or "export-closed" or "export-batch" or "export-loaded" or "export-run" or
                    "export-batch-run" => AgentWritePlan.Export,
                "closed-edit" => AgentWritePlan.ClosedEdit,
                "create-part" or "heavy-fixture" => AgentWritePlan.CreatePart,
                "create-assembly" or "create-assembly-input" => AgentWritePlan.CreateAssembly,
                _ => AgentWritePlan.LiveAssemblyEdit,
            };
            parameters ??= new JsonObject();
            var purpose = "Test order";
#if DEBUG
            if (name == "heavy-fixture")
            {
                purpose = AgentAcceptanceFixture.R3HeavyPurpose;
                parameters["r3HeavyLease"] = "lease";
            }
#endif
            var inventory = open ? AgentDocuments.Inventory(_app) : [];
            var document = open
                ? (JsonObject)JsonSerializer.SerializeToNode(inventory[0], AgentWritePreflight.Wire)!
                : null;
            var evidence = new JsonObject();
            if (saving)
            {
                var folder = Directory.CreateDirectory(Path.Combine(_root, "out")).FullName;
                NativeDestination = Path.Combine(folder, "part.sldprt");
                evidence["outputIdentity"] = JsonSerializer.SerializeToNode(StepOutputInventory.Wire(FileObjectIdentity.ReadDirectory(folder)),
                    AgentWritePreflight.Wire);
                evidence["outputTree"] = new JsonArray();
            }
            if (exporting && !batch)
            {
                var folder = Directory.CreateDirectory(Path.Combine(_root, "out")).FullName;
                Destination = Path.Combine(folder, "part.step");
                evidence["files"] = new ClosedStepInputs(Source, LivePartWritePreflight.ReadFile(Source), folder,
                    StepOutputInventory.Wire(FileObjectIdentity.ReadDirectory(folder)), "part.step", OutputTree: []).ToJson();
            }
            if (batch)
            {
                var folder = Directory.CreateDirectory(Path.Combine(_root, "out")).FullName;
                var targets = new JsonArray();
                foreach (var leaf in new[] { "one.step", "two.step" })
                {
                    var part = Path.Combine(_root, Path.ChangeExtension(leaf, ".sldprt"));
                    File.WriteAllText(part, "saved part " + leaf);
                    Batch.Add((part, Path.Combine(folder, leaf)));
                    targets.Add(new JsonObject
                    {
                        ["target"] = part,
                        ["fileName"] = leaf,
                        ["files"] = new ClosedStepInputs(part, LivePartWritePreflight.ReadFile(part), folder,
                            StepOutputInventory.Wire(FileObjectIdentity.ReadDirectory(folder)), leaf, OutputTree: []).ToJson(),
                    });
                }
                evidence[AgentWritePreflight.BatchEvidence] = new JsonObject
                {
                    ["outputFolder"] = folder,
                    ["outputIdentity"] = JsonSerializer.SerializeToNode(StepOutputInventory.Wire(FileObjectIdentity.ReadDirectory(folder)),
                        AgentWritePreflight.Wire),
                    ["outputTree"] = new JsonArray(),
                    ["targets"] = targets,
                };
            }
            if (name == "export-batch")
                evidence[AgentWritePreflight.BatchEvidence] = new JsonObject();
            if (name == "export-loaded")
                evidence["loadedExport"] = new JsonObject();
            // SPEC/11 §6.4 item 7.
            if (name == "live-edit-referenced")
                evidence[AgentWritePreflight.LoadedPartEvidence] = JsonSerializer.SerializeToNode(
                    new LoadedPartEdit([], [inventory[1]], LeaveDependents: true), AgentWritePreflight.Wire);
            if (name is "live-edit" or "live-edit-referenced" or "live-edit-disk-backup")
                evidence["disk"] = JsonSerializer.SerializeToNode(LivePartWritePreflight.ReadFile(Source), AgentWritePreflight.Wire);
            if (name == "create-assembly")
                evidence["componentInputs"] = new JsonArray();
            if (creationInput || withInput)
            {
                var input = Path.Combine(_root, "input.sldprt");
                File.WriteAllText(input, "saved component");
                evidence["componentInputs"] = JsonSerializer.SerializeToNode(
                    new[] { new AgentAssemblyCreate.Input(input, LivePartWritePreflight.ReadFile(input), null) }, AgentWritePreflight.Wire);
            }
            if (assembly)
            {
                if (!withInput)
                    evidence["componentInputs"] = new JsonArray();
                var files = new List<AssemblyEditFile>();
                if (component)
                    files.Add(new(Component!.Part.Path, LivePartWritePreflight.ReadFile(Component.Part.Path)));
                // As the real preflight does, a declared input's file is listed too.
                if (withInput)
                {
                    var input = Path.Combine(_root, "input.sldprt");
                    if (!unlistedInput)
                        files.Add(new(input, LivePartWritePreflight.ReadFile(input)));
                }
                evidence["assemblyFiles"] = JsonSerializer.SerializeToNode(files, AgentWritePreflight.Wire);
                if (unlisted)
                    evidence["componentCopiesUnlisted"] =
                        JsonSerializer.SerializeToNode(new[] { Component!.Part.Path }, AgentWritePreflight.Wire);
                evidence["assemblySnapshotSha256"] = AgentAssemblySnapshot.Read(Assembly!.Model, CancellationToken.None).Fingerprint();
                Assembly.SnapshotReads = 0;
            }
            if (name == "create-part" || creationInput)
            {
                var template = Path.Combine(_root, "part.prtdot");
                File.WriteAllText(template, "template");
                evidence["template"] = template;
                evidence["templateState"] = JsonSerializer.SerializeToNode(LivePartWritePreflight.ReadFile(template), AgentWritePreflight.Wire);
            }
            var request = new AgentWriteRequest(new InstanceRef(Environment.ProcessId, DateTimeOffset.UnixEpoch), "ctx.SetResult(1);",
                "edits-open-document", [], null, parameters, null, null, "agent-managed", purpose, "worker");
            var weaker = name switch
            {
                "first-save-unverified" => RecoveryLevels.UnverifiedCopy,
                "live-edit-disk-backup" or "live-save-disk-backup" => RecoveryLevels.DiskBackup,
                _ => null,
            };
            // The export stand-in is no independent closed part and has no equation manager, so both checks are waived.
            SafetyWaiver[]? waivers = exporting
                ? [new(SafetyRules.ScopeStepExternalReferences, [Source], "test"), new(SafetyRules.ScopeStepEquations, [Source], "test")]
                : null;
            _plan = new(request, route, "34.0.0", false, "retain-artifacts", untitled || !open ? null : Source, Destination ?? NativeDestination, document,
                evidence, waivers, RecoveryLevel: weaker);
            _real = realPreflight;
            if (realPreflight)
            {
                // The busy check of the real preflight looks for SolidWorks' frame as this process's main window.
                _frame = new WriteCommandFlagTests.Frame();
                request = request with
                {
                    Effect = "edits-open-document",
                    Targets = [inventory[0].DocumentRef],
                    Waivable = ["backup"],
                };
                _plan = AgentWritePreflight.Inspect(request, Instance(), _data, CancellationToken.None, standalone: _ => (false, null, null));
                if (Assembly is not null)
                    Assembly.SnapshotReads = 0;
            }
        }

        private static readonly int NoCommand = Convert.ToInt32(Enum.Parse(System.Reflection.Assembly.Load("SolidWorks.Interop.swcommands")
            .GetType("SolidWorks.Interop.swcommands.swCommands_e", throwOnError: true)!, "swCommands_NoCommand"),
            System.Globalization.CultureInfo.InvariantCulture);

        private AttachedInstance Instance() => new(Environment.ProcessId, DateTimeOffset.UnixEpoch, "34.0.0", _app);

        internal ISldWorks App => _app;
        /// <summary>The document the plan approved.</summary>
        internal JsonObject? Approved => _plan.Document;
        /// <summary>The component of an "empty-assembly" route that has one.</summary>
        internal AssemblyComponent? Component { get; private set; }
        /// <summary>What happens as the real repeated preflight looks for the target's holders.</summary>
        internal Action? AtPreflight { get; set; }
        internal Part Part { get; }
        /// <summary>The native file of the "first-save-run" route.</summary>
        internal string? NativeDestination { get; private set; }
        internal AgentWriteAct.Runtime? Runtime { get; private set; }
        /// <summary>The sources and STEP files of the "export-batch-run" route.</summary>
        internal List<(string Source, string Destination)> Batch { get; } = [];
        /// <summary>The STEP file of the "export-run" route.</summary>
        internal string? Destination { get; private set; }
        /// <summary>The copy the "export-run" route opened to export from.</summary>
        internal Part? PrivateCopy { get; private set; }
        /// <summary>What happens as each output is found to be held by no document.</summary>
        internal Action? Publishing { get; set; }
        /// <summary>The target of the "empty-assembly" route, which has no components.</summary>
        internal Assembly? Assembly { get; }
        /// <summary>The route's target while it is open: it is first in the list and active.</summary>
        internal ModelDoc2? Target { get; set; }
        /// <summary>The other open parts.</summary>
        internal List<Part> Open { get; } = [];
        internal Part[] Bystanders => [.. Open];
        /// <summary>How often the open documents were listed.</summary>
        internal int Listings { get; private set; }
        /// <summary>The component input the act opened.</summary>
        internal Part? Input { get; private set; }
        /// <summary>How often <c>CommandInProgress</c> was set.</summary>
        internal int Holds { get; private set; }
        /// <summary>What happens while SolidWorks opens the input.</summary>
        internal Action? Opening { get; set; }
        /// <summary>SolidWorks' working directory; the test's folder unless set.</summary>
        internal string? WorkingDirectory { get; set; }
        /// <summary>What happens as a file's references are searched, and as the working directory is set.</summary>
        internal Action<string>? Searching { get; set; }
        internal Action? Restoring { get; set; }
        /// <summary>What NewDocument answers; without it, reaching NewDocument ends the run.</summary>
        internal Func<ModelDoc2>? Creating { get; set; }
        internal Action? Closing { get; set; }
        /// <summary>While set, closing the input leaves it open.</summary>
        internal bool InputStaysLoaded { get; set; }
        /// <summary>The clean-documents setting of this act's data root.</summary>
        internal string CleanDocuments
        {
            set => File.WriteAllText(Path.Combine(_data.Root, CleanDocumentSetting.SessionFile), value);
        }
        /// <summary>The setting of the same rule for the protected parts of an assembly edit.</summary>
        internal string CleanProtectedParts
        {
            set => File.WriteAllText(Path.Combine(_data.Root, CleanDocumentSetting.ProtectedPartsFile), value);
        }
        /// <summary>The lines the clean-documents rule wrote.</summary>
        internal List<string> ShadowLines { get; } = [];
        /// <summary>The lines the compute-time checks wrote.</summary>
        internal List<string> TimeChecks { get; } = [];
        /// <summary>The job's unused compute time, as the act is told it.</summary>
        internal TimeSpan? ComputeLeft { get; set; }
        /// <summary>Each step the act names while it captures a checkpoint.</summary>
        internal Action<string>? Phase { get; set; }
        /// <summary>What the snippet does.</summary>
        internal Action? Snippet { get; set; }
        /// <summary>What happens during the repeated preflight.</summary>
        internal Action? Rechecking { get; set; }
        internal Action? AfterRecheckRead { get; set; }
        /// <summary>The checkpointed document the last repeated preflight was told of.</summary>
        internal AgentDocumentState? Checkpointed { get; private set; }
        internal Action<ChangeBoundary>? Boundary { get; set; }
        internal List<JobFinding> Findings { get; } = [];
        internal JsonObject? Result { get; private set; }
        internal string Source { get; }
        internal List<string> Events { get; } = [];
        internal string BackupDirectory => Path.Combine(_data.BackupsDir, ChangeId);

        /// <summary>Runs the act until the recheck or the Acting boundary stops it, and returns what ended it.</summary>
        internal Exception Run(bool stopAtRecheck) =>
            Assert.IsAssignableFrom<Exception>(Start(stopAtRecheck, stopAtActing: true));

        /// <summary>Runs a live edit to its end, and returns what failed it, or null.</summary>
        internal Exception? RunThrough() => Start(stopAtRecheck: false, stopAtActing: false);

        private Exception? Start(bool stopAtRecheck, bool stopAtActing)
        {
            var journal = WorkerJournal.Open(new JournalStore(Path.Combine(_root, "journal.json")), Environment.ProcessId,
                DateTimeOffset.UnixEpoch, (_, _) => true, new TestLog(), TimeProvider.System, swMajor: 34);
            var assemblyCopy = Assembly?.Copy();
            var copy = assemblyCopy is null ? CopyPart() : assemblyCopy.Model;
            // A part missing from the document list is not seen to be loaded by the copy either.
            var reopened = new ReopenedCopy(copy, () => { })
            {
                Loaded = Component is null || Component.Member is not null || !Open.Contains(Component.Part) ? [] : [Component.Part.Path],
                Opened = assemblyCopy is null ? null : assemblyCopy.OpenedFrom,
            };
            var hidden = new HiddenDoc<ModelDoc2>(reopened, new RecordingJournal([]),
                new LeftoverDocuments(), new UnrestoredVisibility(), new TestLog(), TimeProvider.System);
            var request = new AgentWriteActRequest(ChangeId, "session", Guid.NewGuid().ToString("N"), _plan.ComputeHash(), _plan);
            AgentWriteAct? act = null;
            act = new AgentWriteAct(request, Instance(),
                _data, CallerContext.Windows, hidden, journal, new Holding(),
                boundary =>
                {
                    Events.Add(boundary.ToString().ToLowerInvariant());
                    Boundary?.Invoke(boundary);
                    if (stopAtActing)
                        throw new Reached();
                },
                (runtime, _, _) =>
                {
                    Runtime = (AgentWriteAct.Runtime)runtime;
                    IEnumerable<(string, string)> exports = Destination is { } step ? [(Source, step)] : Batch;
                    foreach (var (source, destination) in exports)
                        ((AgentWriteAct.Runtime)runtime).Export(SwPath.From(source, CallerContext.Windows),
                            SwPath.From(destination, CallerContext.Windows));
                    Snippet?.Invoke();
                    return null;
                }, Findings.Add, TestContext.Current.CancellationToken, checkpointPhase: phase => Phase?.Invoke(phase))
            {
                BusyWith = () => null,
                ComputeLeft = () => ComputeLeft ?? TimeSpan.FromHours(1),
                ShadowLog = ShadowLines.Add,
                TimeCheckLog = TimeChecks.Add,
                OutputClosedWith = _ => Publishing?.Invoke(),
                StandaloneWith = _ =>
                {
                    AtPreflight?.Invoke();
                    return (false, null, null);
                },
                RecheckWith = _real ? null : checkpointed =>
                {
                    Checkpointed = checkpointed;
                    if (Assembly is not null)
                    {
                        act!.RecheckedAssembly = AgentAssemblySnapshot.Read(Assembly.Model, CancellationToken.None);
                        AfterRecheckRead?.Invoke();
                    }
                    Events.Add($"recheck [{Backups()}]");
                    Rechecking?.Invoke();
                    if (stopAtRecheck)
                        throw new Reached();
                },
            };
            return Record.Exception(() => Result = act.Run());
        }

        // The reopened copy has whatever body the live part has, so only the kept geometry can tell that the solid changed.
        private ModelDoc2 CopyPart() => new Part { Follows = () => Part.Faces }.Model;

        private string Backups()
        {
            if (!Directory.Exists(BackupDirectory))
                return "no backup folder";
            var files = Directory.EnumerateFiles(BackupDirectory, "*", SearchOption.AllDirectories).ToArray();
            var kinds = new List<string>();
            if (files.Any(file => Path.GetFileName(file) == "backup.SLDPRT"))
                kinds.Add("disk");
            if (files.Any(file => Path.GetFileName(file) == "checkpoint.json"))
                kinds.Add("checkpoint");
            if (files.Any(file => Path.GetFileName(Path.GetDirectoryName(file)) == AgentUnverifiedCopy.Folder))
                kinds.Add("unverified");
            return string.Join('+', kinds);
        }

        private static ISldWorks AppStandIn(bool events, params (string, Func<object?[], object?>)[] answers) => events
            ? StandIn.Create<CleanDocumentsTests.IShadowApp>(
                [.. answers, .. CleanDocumentsTests.Events<DSldWorksEvents_Event>([], static () => false)])
            : StandIn.Create<ISldWorks>(answers);

        public void Dispose()
        {
            CheckedActRecheckTests.Part.RaiseEvents = false;
            _frame?.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }
}
