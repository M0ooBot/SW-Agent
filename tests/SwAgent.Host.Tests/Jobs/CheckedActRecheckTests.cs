using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/12: the cheap target check of a checked act, and the checkpoint capture as its own validation.</summary>
[Collection(TestFrame)]
public sealed partial class CheckedActRecheckTests
{
    /// <summary>The collection of the tests that show a window of this process as SolidWorks' frame: one at a time.</summary>
    internal const string TestFrame = "test frame window";

    private static readonly string[] Configurations = ["Default"];
    private static readonly bool[] AllSuppressed = [true];

    public interface IPartModel : ModelDoc2, PartDoc;
    public interface IEventPart : IPartModel, DPartDocEvents_Event;

    [Theory]
    [InlineData("none")]
    [InlineData("stamp")]
    [InlineData("dirty")]
    [InlineData("title")]
    [InlineData("path")]
    public Task The_approved_document_must_still_be_in_its_observed_state(string drift) => OnSta(() =>
    {
        var part = new Part();
        var app = App(part);
        var approved = (JsonObject)JsonSerializer.SerializeToNode(AgentDocuments.Inventory(app).Single(), AgentWritePreflight.Wire)!;
        part.Drift(drift);

        var error = Record.Exception(() => AgentWriteAct.RequireApprovedTarget(app, busy: null, approved, Request()));

        if (drift == "none")
            Assert.Null(error);
        else
            Assert.Equal(SafetyRules.PlumbingScopeDrift, SafetyRules.RuleOf(Assert.IsType<IOException>(error)));
    });

    [Fact]
    public Task A_busy_user_is_refused_before_the_document_is_read() => OnSta(() =>
    {
        var app = StandIn.Create<ISldWorks>();
        Assert.Throws<WritePreflight.BusyException>(() => AgentWriteAct.RequireApprovedTarget(app, "active sketch", approved: null, Request()));
        AgentWriteAct.RequireApprovedTarget(app, busy: null, approved: null, Request());
    });

    [Theory]
    [InlineData("changed")]
    [InlineData("closed")]
    public Task A_measured_edit_of_a_target_that_drifted_is_refused_as_stale(string drift) => OnSta(() =>
    {
        var part = new Part();
        var open = new List<object> { part.Model };
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => open.ToArray()));
        var approved = (JsonObject)JsonSerializer.SerializeToNode(AgentDocuments.Inventory(app).Single(), AgentWritePreflight.Wire)!;
        if (drift == "changed")
            part.Drift("stamp");
        else
            open.Clear();

        var stale = Assert.Throws<StaleMeasurementException>(() => AgentWriteAct.RequireApprovedTarget(app, busy: null, approved,
            Request(expectedState: "state:measured")));

        var finding = stale.Finding("target");
        Assert.Equal("staleState", finding.Kind);
        Assert.Equal(drift == "closed", finding.Detail!.Contains("\"observed\":null", StringComparison.Ordinal));
    });

    [Fact]
    public Task A_closed_target_named_by_path_is_scope_drift() => OnSta(() =>
    {
        var part = new Part();
        var open = new List<object> { part.Model };
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => open.ToArray()));
        var approved = (JsonObject)JsonSerializer.SerializeToNode(AgentDocuments.Inventory(app).Single(), AgentWritePreflight.Wire)!;
        open.Clear();

        var error = Assert.Throws<IOException>(() => AgentWriteAct.RequireApprovedTarget(app, busy: null, approved,
            Request(targets: [@"C:\Parts\Bracket.sldprt"])));

        Assert.Equal(SafetyRules.PlumbingScopeDrift, SafetyRules.RuleOf(error));
    });

    [Fact]
    public void Only_a_backup_folder_that_holds_a_file_is_reported_as_retained()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Assert.Null(JobRunner.RetainedBackupFinding(Path.Combine(root, "absent")));
            Directory.CreateDirectory(Path.Combine(root, "snapshot"));
            Assert.Null(JobRunner.RetainedBackupFinding(root));
            File.WriteAllText(Path.Combine(root, "snapshot", "part.sldprt"), "copy");
            const string Retained = "The folder and what it holds are retained for this change.";
            Assert.Equal("backupRetained", JobRunner.RetainedBackupFinding(root)!.Kind);
            // Other routes' verified backups carry manifests of their own names.
            foreach (var manifest in new[] { "live-part-manifest.json", "manifest.json" })
            {
                File.WriteAllText(Path.Combine(root, "snapshot", manifest), "{}");
                Assert.Equal(Retained, JobRunner.RetainedBackupFinding(root)!.Detail);
            }

            var checkpoint = Directory.CreateDirectory(Path.Combine(root, "work", "checkpoint-1")).FullName;
            File.WriteAllText(Path.Combine(checkpoint, "checkpoint-1.sldasm"), "copy");
            Assert.Equal(Retained + " checkpoint-1 holds no checkpoint manifest, so it is not a verified backup.",
                JobRunner.RetainedBackupFinding(root)!.Detail);
            File.WriteAllText(Path.Combine(checkpoint, "checkpoint.json"), "{}");
            Assert.Equal(Retained, JobRunner.RetainedBackupFinding(root)!.Detail);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_backup_folder_that_cannot_be_read_is_reported_as_retained()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var sealedFolder = new DirectoryInfo(Path.Combine(root, "sealed"));
        sealedFolder.Create();
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory,
            AccessControlType.Deny);
        var access = sealedFolder.GetAccessControl();
        access.AddAccessRule(deny);
        sealedFolder.SetAccessControl(access);
        try
        {
            Assert.Equal("backupRetained", JobRunner.RetainedBackupFinding(root)!.Kind);
        }
        finally
        {
            access.RemoveAccessRule(deny);
            sealedFolder.SetAccessControl(access);
            Directory.Delete(root, recursive: true);
        }
    }

    private static AgentWriteRequest Request(string? expectedState = null, string[]? targets = null) =>
        new(new InstanceRef(42, DateTimeOffset.UnixEpoch), "ctx.SetResult(1);", "edits-open-document", targets ?? ["document:one"], null,
            new JsonObject(), null, null, "agent-managed", "Test order", "worker") { ExpectedState = expectedState };

    [Theory]
    [InlineData("none")]
    [InlineData("property-during-save")]
    [InlineData("property-during-reopen")]
    [InlineData("source-file-during-reopen")]
    [InlineData("copy-file-during-reopen")]
    [InlineData("stamp-after-final-read")]
    public async Task A_change_injected_during_the_checkpoint_capture_is_refused(string injection)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var source = Path.Combine(root, "source.sldprt");
            File.WriteAllText(source, "saved part");
            await OnSta(() =>
            {
                var live = new Part { Path = source };
                var copy = new Part();
                var copyPath = "";
                var activeReads = 0;
                var app = App(live, () =>
                {
                    // The second active-document read follows the capture's final content read.
                    if (injection == "stamp-after-final-read" && ++activeReads == 2)
                        live.Drift("stamp");
                });
                live.Saving = path =>
                {
                    copyPath = path;
                    File.WriteAllText(path, "native checkpoint");
                    if (injection == "property-during-save")
                        live.Properties = ["Added"];
                };
                var host = new ReopenedCopy(copy.Model, () =>
                {
                    if (injection == "property-during-reopen")
                        live.Properties = ["Added"];
                    if (injection == "source-file-during-reopen")
                        File.WriteAllText(source, "changed on disk");
                    if (injection == "copy-file-during-reopen")
                        File.WriteAllText(copyPath, "changed copy");
                });
                var hidden = new HiddenDoc<ModelDoc2>(host, new RecordingJournal([]), new LeftoverDocuments(),
                    new UnrestoredVisibility(), new TestLog(), TimeProvider.System);
                var expected = AgentDocuments.Inventory(app).Single();

                var error = Record.Exception(() => AgentDocuments.CaptureCheckpoint(app, expected, root, hidden,
                    TestContext.Current.CancellationToken));

                var manifests = Directory.EnumerateFiles(root, "checkpoint.json", SearchOption.AllDirectories);
                if (injection == "none")
                {
                    Assert.Null(error);
                    Assert.Single(manifests);
                }
                else
                {
                    Assert.IsAssignableFrom<IOException>(error);
                    Assert.Empty(manifests);
                }
            });
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task A_checkpoint_of_a_part_with_a_suppressed_cut_and_pattern_states_what_it_did_not_compare()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await OnSta(() =>
            {
                Part live = new() { Tree = SuppressedTree() }, copy = new() { Tree = SuppressedTree() };
                live.Saving = path => File.WriteAllText(path, "native checkpoint");
                var hidden = new HiddenDoc<ModelDoc2>(new ReopenedCopy(copy.Model, () => { }), new RecordingJournal([]),
                    new LeftoverDocuments(), new UnrestoredVisibility(), new TestLog(), TimeProvider.System);
                var app = App(live);

                var checkpoint = AgentDocuments.CaptureCheckpoint(app, AgentDocuments.Inventory(app).Single(), root, hidden,
                    TestContext.Current.CancellationToken);

                Assert.Contains(checkpoint.ObservationGaps,
                    gap => gap.StartsWith("suppressed features: 3.", StringComparison.Ordinal));
            });
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // A suppressed cut with its sketch, then a suppressed pattern.
    private static Feature SuppressedTree()
    {
        var relations = StandIn.Create<SketchRelationManager>(("GetRelations", _ => null), ("GetRelationsCount", _ => 0));
        var sketch = StandIn.Create<Sketch>(("get_RelationManager", _ => relations),
            ("get_ModelToSketchTransform", _ => StandIn.Create<MathTransform>(
                ("get_ArrayData", _ => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }))),
            ("GetSketchPoints2", _ => null), ("GetSketchSegments", _ => null),
            ("GetSketchBlockInstances", _ => null), ("GetSketchTextSegments", _ => null));
        Feature Row(string name, string type, Feature? child, Feature? next) => StandIn.Create<Feature>(("get_Name", _ => name),
            ("GetTypeName2", _ => type), ("IsSuppressed2", _ => AllSuppressed), ("IsSuppressed", _ => true),
            ("GetSpecificFeature2", _ => sketch), ("GetFirstSubFeature", _ => child), ("GetNextFeature", _ => next),
            ("GetNextSubFeature", _ => null), ("GetFirstDisplayDimension", _ => null));
        return Row("Cut1", "Cut", Row("Sketch2", "ProfileFeature", null, null), Row("LPattern1", "LPattern", null, null));
    }

    private static async Task OnSta(Action body)
    {
        using var sta = new StaRunner("checked act STA", new ComMessageFilter());
        await sta.RunAsync(body);
    }

    private static ISldWorks App(Part part, Action? activeRead = null) => StandIn.Create<ISldWorks>(
        ("GetDocuments", _ => new object[] { part.Model }),
        ("get_ActiveDoc", _ =>
        {
            activeRead?.Invoke();
            return part.Model;
        }));

    /// <summary>An empty visible part whose observed state and custom properties a test can change.</summary>
    internal sealed class Part
    {
        private int _stamp = 20;
        private bool _dirty;
        internal string Title { get; set; } = "Bracket";
        internal bool Visible { get; set; } = true;
        private int _faces;
        /// <summary>The faces of its one solid body; zero for a part without a body.</summary>
        internal int Faces { get => Follows?.Invoke() ?? _faces; set => _faces = value; }
        /// <summary>For a reopened copy: the faces of the part it was copied from, as they are now.</summary>
        internal Func<int>? Follows { get; init; }
        internal bool ReadOnly { get; set; }

        /// <summary>How often its feature tree was walked: one per content read.</summary>
        internal int ContentReads { get; private set; }

        /// <summary>The persistent references of its selected entities.</summary>
        internal List<byte[]> Picks { get; } = [];

        /// <summary>Pairs of references SolidWorks calls one entity although their bytes differ.</summary>
        internal List<(byte, byte)> SameEntities { get; } = [];

        internal string Path { get; set; } = "";
        internal Feature? Tree { get; set; }
        internal string[] Properties { get; set; } = [];
        internal Action<string>? Saving { get; set; }
        /// <summary>What happens as its content or its unit settings are read.</summary>
        internal Action<string>? Reading { get; set; }
        /// <summary>What happens as it is shown or hidden.</summary>
        internal Action? Showing { get; set; }
        internal IPartModel Model { get; }

        /// <summary>Parts made on this thread while this is set raise events, as SolidWorks' documents do.</summary>
        [ThreadStatic]
        internal static bool RaiseEvents;

        private readonly Dictionary<string, List<Delegate>> _handlers = new(StringComparer.Ordinal);

        private IPartModel StandInModel(params (string, Func<object?[], object?>)[] answers) => RaiseEvents
            ? StandIn.Create<IEventPart>([.. answers, .. CleanDocumentsTests.Events<DPartDocEvents_Event>(_handlers, static () => false)])
            : StandIn.Create<IPartModel>(answers);

        /// <summary>Raises an event on a part made while <see cref="RaiseEvents"/> was set.</summary>
        internal void Raise(string name, params object[] args)
        {
            foreach (var handler in _handlers.GetValueOrDefault(name, []).ToArray())
                handler.DynamicInvoke(args);
        }

        /// <summary>What its unit preferences read.</summary>
        internal int Units { get; set; }

        internal Part()
        {
            var manager = StandIn.Create<CustomPropertyManager>(("GetNames", _ => Properties),
                ("get_Count", _ => Properties.Length),
                ("Get6", args =>
                {
                    args[2] = args[3] = "value";
                    args[4] = args[5] = false;
                    return (int)swCustomInfoGetResult_e.swCustomInfoGetResult_ResolvedValue;
                }),
                ("GetType2", _ => (int)swCustomInfoType_e.swCustomInfoText));
            var extension = StandIn.Create<ModelDocExtension>(
                ("GetPersistReference3", args => (byte[])args[0]!),
                ("IsSamePersistentID", args =>
                {
                    var (first, second) = (((byte[])args[0]!)[0], ((byte[])args[1]!)[0]);
                    return first == second || SameEntities.Contains((first, second))
                        ? (int)swObjectEquality.swObjectSame : (int)swObjectEquality.swObjectNotSame;
                }),
                ("HasDesignTable", _ => false), ("GetUserPreferenceInteger", _ =>
                {
                    Reading?.Invoke("settings");
                    return Units;
                }), ("GetModelViewCount", _ => Visible ? 1 : 0),
                ("get_NeedsRebuild2", _ => (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt),
                ("GetWhatsWrongCount", _ => 0), ("ListExternalFileReferencesCount", _ => 0),
                ("GetDependencies", _ => null), ("get_CustomPropertyManager", _ => manager),
                ("SaveAs3", args =>
                {
                    Saving!((string)args[0]!);
                    return true;
                }));
            var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
            var configurations = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => configuration));
            Model = StandInModel(
                ("GetType", _ => (int)swDocumentTypes_e.swDocPART), ("FeatureByPositionReverse", _ => null),
                ("GetUpdateStamp", _ => _stamp), ("get_ConfigurationManager", _ => configurations),
                ("GetPathName", _ => Path), ("GetTitle", _ => Title), ("GetSaveFlag", _ => _dirty),
                ("get_Visible", _ => Visible), ("IsOpenedReadOnly", _ => ReadOnly),
                ("set_Visible", args =>
                {
                    Showing?.Invoke();
                    Visible = (bool)args[0]!;
                    return null;
                }),
                ("GetActiveSketch2", _ => null), ("IsEditingSelf", _ => true), ("get_MaterialPropertyValues", _ => null),
                ("GetMaterialPropertyName2", args =>
                {
                    args[1] = "";
                    return "";
                }), ("GetConfigurationNames", _ => Configurations),
                ("GetActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => "Default"))),
                ("get_Extension", _ => extension), ("ClearSelection2", _ => null),
                ("GetBodies2", args => Faces == 0 || (int)args[0]! == (int)swBodyType_e.swSheetBody ? null : new object[] { Body(Faces) }),
                ("FirstFeature", _ =>
                {
                    ContentReads++;
                    Reading?.Invoke("content");
                    return Tree;
                }),
                ("get_SelectionManager", _ => StandIn.Create<SelectionMgr>(("GetSelectedObjectCount2", _ => Picks.Count),
                    ("GetSelectedObject6", args => Picks[(int)args[0]! - 1]),
                    ("GetSelectedObjectType3", _ => 2), ("GetSelectedObjectMark", _ => 0))));
        }

        // A solid body whose copy keeps the face count it had; two bodies coincide in place, and topology tells them apart.
        private static Body2 Body(int faces) => StandIn.Create<Body2>(("Copy", _ => Body(faces)), ("GetFaceCount", _ => faces),
            ("GetEdgeCount", _ => 12), ("GetVertexCount", _ => 8), ("get_Name", _ => "Body1"),
            ("GetCoincidenceTransform2", args =>
            {
                args[1] = StandIn.Create<MathTransform>(("get_ArrayData", _ => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }));
                return true;
            }));

        internal void Drift(string kind)
        {
            if (kind == "stamp")
                _stamp++;
            else if (kind == "dirty")
                _dirty = true;
            else if (kind == "title")
                Title = "Renamed";
            else if (kind == "path")
                Path = @"C:\elsewhere\Bracket.sldprt";
        }
    }

    /// <summary>A hidden-open host whose one open returns the reopened copy.</summary>
    internal sealed class ReopenedCopy(ModelDoc2 copy, Action opening) : IHiddenDocHost<ModelDoc2>
    {
        private string? _open;

        /// <summary>The documents the copy refers to, which are open in their own windows.</summary>
        internal string[] Loaded { get; set; } = [];
        /// <summary>What the copy is told when it is opened: its file.</summary>
        internal Action<string>? Opened { get; set; }

        public bool GetDocumentVisible(int type) => true;
        public void SetDocumentVisible(bool visible, int type) { }
        public IReadOnlyList<OpenDocument> OpenDocuments() =>
            [.. Loaded.Select(path => new OpenDocument(path, System.IO.Path.GetFileName(path), true)),
                .. _open is null ? Array.Empty<OpenDocument>() : [new OpenDocument(_open, System.IO.Path.GetFileName(_open), false)]];
        public IReadOnlyList<(string Held, string Holder)> ReferencedByVisibleDocuments() => [];
        public IReadOnlyList<string> Dependencies(string path) => Loaded;

        public ModelDoc2? Open(string path, int type, out int errors, out int warnings)
        {
            opening();
            errors = warnings = 0;
            _open = path;
            Opened?.Invoke(path);
            return copy;
        }

        public string PathOf(ModelDoc2 document) => _open!;
        public void Release(ModelDoc2 document) { }
        public void QuitDoc(string name) => _open = null;
        public void CollectReleasedWrappers() { }
    }
}
