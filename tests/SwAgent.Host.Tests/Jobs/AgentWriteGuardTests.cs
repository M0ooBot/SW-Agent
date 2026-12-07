using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Journal;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AgentWriteGuardTests
{
    private const string Owner = "fixture-owner";
    private const string Origin = "c_00000000000000000000000001";

    [Fact]
    public Task Failed_preference_restore_denies_the_edit_and_reports_the_durable_original() => OnSta(() =>
    {
        using var temp = new TempFolder();
        var store = new JournalStore(Path.Combine(temp.Path, "journal.json"));
        var journal = OpenJournal(store);
        var toggle = true;
        var app = StandIn.Create<ISldWorks>(
            ("GetUserPreferenceToggle", _ => toggle),
            ("SetUserPreferenceToggle", args =>
            {
                Assert.Equal((int)swUserPreferenceToggle_e.swInputDimValOnCreate, args[0]);
                if (!(bool)args[1]!)
                    toggle = false;
                return true; // A successful setter still needs a matching readback.
            }));
        var findings = new List<JobFinding>();
        var approved = Model("Approved");
        using var ui = new UiDocumentScope();
        var runtime = new AgentWriteAct.Runtime(app, CallerContext.Windows, CancellationToken.None);
        var act = MakeAct(app, temp.Path, journal, new JsonObject
        {
            ["preferences"] = new JsonArray(AgentWriteRequest.InputDimensionToggle),
        }, (scope, model, _) =>
        {
            Assert.Same(approved, model);
            Assert.Throws<InvalidOperationException>(() => ((AgentWriteAct.Runtime)scope).WithPreference(PreferenceType.Toggle,
                (int)swUserPreferenceToggle_e.swInputDimValOnCreate, PreferenceEntry.ToJson(false), () => Assert.False(toggle)));
            return JsonValue.Create("snippet caught the preference error");
        }, findings.Add);

        var refusal = Assert.Throws<IOException>(() =>
            act.ExecuteInMemoryEdit(runtime, approved, null!, ui, ui.Identify(approved)));
        Assert.Contains("was not restored", refusal.Message, StringComparison.Ordinal);
        Assert.True(runtime.Denied);
        Assert.False(toggle);
        Assert.True(Assert.IsType<PreferenceEntry>(Assert.Single(journal.Entries)).Old.GetBoolean());
        Assert.Single(store.Load()!.Instances);
        var finding = Assert.Single(findings);
        Assert.Equal("preferenceUnrestored", finding.Kind);
        Assert.Equal(AgentWriteRequest.InputDimensionToggle, finding.Path);
        Assert.Contains("journal for replay", finding.Detail, StringComparison.Ordinal);
    });

    [Theory]
    [InlineData("created-foreign", "exact part supplied")]
    [InlineData("live-foreign", "exact part supplied")]
    [InlineData("created-inactive", "no longer the exact visible document")]
    [InlineData("duplicate", "supports one batch")]
    public Task Batch_rejects_foreign_or_inactive_targets_and_a_second_scope(string scenario, string reason) => OnSta(() =>
    {
        using var temp = new TempFolder();
        var store = new JournalStore(Path.Combine(temp.Path, "journal.json"));
        var journal = OpenJournal(store);
        var approved = Model("Approved");
        var foreign = Model("Foreign");
        var commandInProgress = false;
        var settingsWrites = 0;
        var app = StandIn.Create<ISldWorks>(
            ("GetDocuments", _ => new[] { approved, foreign }),
            ("get_ActiveDoc", _ => scenario == "created-inactive" ? foreign : approved),
            ("get_CommandInProgress", _ => commandInProgress),
            ("set_CommandInProgress", args => { settingsWrites++; commandInProgress = (bool)args[0]!; return null; }));
        using var ui = new UiDocumentScope();
        var runtime = new AgentWriteAct.Runtime(app, CallerContext.Windows, CancellationToken.None);
        var act = MakeAct(app, temp.Path, journal, new JsonObject(), (scope, _, _) =>
        {
            var batchRuntime = (AgentWriteAct.Runtime)scope;
            if (scenario == "duplicate")
            {
                using var batch = batchRuntime.BeginBatch(approved);
            }
            var supplied = scenario.EndsWith("-foreign", StringComparison.Ordinal) ? foreign : approved;
            using var refused = batchRuntime.BeginBatch(supplied);
            return null;
        }, _ => { });

        var refusal = Assert.Throws<IOException>(() => act.ExecuteInMemoryEdit(runtime, approved, null!, ui,
            ui.Identify(approved), requireCreatedPart: scenario.StartsWith("created-", StringComparison.Ordinal)));
        Assert.Contains(reason, refusal.Message, StringComparison.Ordinal);
        Assert.True(runtime.Denied);
        Assert.False(commandInProgress);
        Assert.Empty(journal.Entries);
        Assert.Equal(scenario == "duplicate" ? 2 : 0, settingsWrites);
    });

    [Theory]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    [InlineData(2, true, false)]
    [InlineData(2, false, true)]
    public void Recheck_preserves_assembly_stamp_and_dirty_changes_and_defers_part_changes(int type, bool changeStamp, bool changeDirty)
    {
        var approved = new AgentDocumentState("document:fixture", "", "Fixture", "Default", false, 10, type, true);
        var observed = approved with { Stamp = changeStamp ? 11 : 10, Dirty = changeDirty };

        Assert.Equal(type == 1 ? approved : observed, AgentFirstSaveSet.RecheckState(observed, approved));
        var changedConfiguration = observed with { Configuration = "Other" };
        Assert.Equal("Other", AgentFirstSaveSet.RecheckState(changedConfiguration, approved).Configuration);
    }

    [Fact]
    public Task Checkpoint_witness_refuses_a_foreign_owner_without_entering_the_copy() => OnSta(() =>
    {
        var model = Model("Owned");
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => new[] { model }));
        var state = AgentDocuments.Observe(app, model);
        var artifact = AgentDocuments.Own(app, Origin, state, isHolding: () => true, ownerSessionId: Owner);
        var target = new AgentFirstSaveSetTarget(state.DocumentRef, "owned.sldprt", state, artifact, Origin);

        Assert.Throws<IOException>(() => AgentDocuments.FirstSaveCheckpointWitness(target, "foreign-session"));
        var entered = false;
        AgentDocuments.FirstSaveCheckpointWitness(target, Owner)("copy.sldprt", () => entered = true);
        Assert.True(entered);
        _ = AgentDocuments.Inventory(StandIn.Create<ISldWorks>(("GetDocuments", _ => Array.Empty<ModelDoc2>())));
    });

    private static ModelDoc2 Model(string title) => StandIn.Create<ModelDoc2>(
        ("GetTitle", _ => title),
        ("GetPathName", _ => ""),
        ("GetType", _ => 1),
        ("get_Visible", _ => true),
        ("GetSaveFlag", _ => false),
        ("GetUpdateStamp", _ => 1),
        ("GetActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => "Default"))),
        ("get_ConfigurationManager", _ => StandIn.Create<ConfigurationManager>(
            ("get_ActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => "Default"))))),
        ("get_Extension", _ => StandIn.Create<ModelDocExtension>(("GetWhatsWrongCount", _ => 0))),
        ("EditRebuild3", _ => true));

    private static AgentWriteAct MakeAct(ISldWorks app, string data, WorkerJournal journal, JsonObject arguments,
        Func<IKitRuntime, ModelDoc2?, ScriptParams, JsonNode?> execute, Action<JobFinding> report)
    {
        var instance = new InstanceRef(42, DateTimeOffset.UnixEpoch);
        var request = new AgentWriteRequest(instance, "fixture", "edits-open-document", [], null, arguments, "part",
            null, "agent-managed", "Fixture edit", "fixture-worker", OwnerSessionId: Owner);
        var plan = new AgentWritePlan(request, AgentWritePlan.CreatePart, "34.0.0", false, "retain-artifacts",
            null, null, null, new JsonObject());
        return new(new(Origin, Owner, Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan),
            new(instance.Pid, instance.Start, "34.0.0", app), new DataRoot(data), CallerContext.Windows,
            null!, journal, new HeldInput(), _ => throw new InvalidOperationException("Unexpected write boundary."),
            execute, report, CancellationToken.None);
    }

    private static WorkerJournal OpenJournal(JournalStore store) =>
        WorkerJournal.Open(store, 42, DateTimeOffset.UnixEpoch, (_, _) => true, new TestLog(), TimeProvider.System, swMajor: 34);

    private static async Task OnSta(Action action)
    {
        using var sta = new StaRunner("agent guard fixture", new ComMessageFilter());
        await sta.RunAsync(action).WaitAsync(TestContext.Current.CancellationToken);
    }

    private sealed class TempFolder : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("swagent-write-guard-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class HeldInput : IWriteInputHold
    {
        public bool IsHolding => true;
        public bool WasReleasedByUser => false;
    }
}
