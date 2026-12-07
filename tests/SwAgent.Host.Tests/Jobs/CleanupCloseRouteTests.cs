using SwAgent.Core.Safety;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// #66: closing a document makes SolidWorks activate another window, and activating a part with a pending rebuild rebuilds it. A
/// cleanup close is steered onto a window with nothing to rebuild, or refused before anything closes.
/// </summary>
public sealed class CleanupCloseRouteTests
{
    private static CloseWindow Window(string name, bool pending = false, bool visible = true, bool? landable = null) =>
        new("document:" + name, name, visible, pending, landable ?? (visible && !pending));

    [Fact]
    public void With_nothing_waiting_for_a_rebuild_the_close_is_direct()
    {
        CloseWindow[] windows = [Window("Part1"), Window("Part2"), Window("Part3"), Window("Hidden", pending: true, visible: false)];

        Assert.IsType<CloseRoute.Direct>(AgentDocuments.PlanClose(windows, "document:Part3", "document:Part2", []));
    }

    [Fact]
    public void A_close_returns_to_the_active_window_when_another_part_waits_for_a_rebuild()
    {
        CloseWindow[] windows = [Window("Part1"), Window("Part2", pending: true), Window("Part3"), Window("Part4")];

        var route = Assert.IsType<CloseRoute.Steered>(AgentDocuments.PlanClose(windows, "document:Part4", "document:Part3", []));

        Assert.Equal("document:Part4", route.Landing.DocumentRef);
    }

    [Fact]
    public void A_pending_or_closing_active_window_hands_the_focus_to_a_kept_window_before_a_later_artifact()
    {
        CloseWindow[] windows = [Window("Kept"), Window("Later"), Window("Pending", pending: true), Window("Closing")];

        var fromPending = Assert.IsType<CloseRoute.Steered>(AgentDocuments.PlanClose(windows, "document:Pending", "document:Closing",
            ["document:Later"]));
        var fromClosing = Assert.IsType<CloseRoute.Steered>(AgentDocuments.PlanClose(windows, "document:Closing", "document:Closing",
            ["document:Later"]));

        Assert.Equal("document:Kept", fromPending.Landing.DocumentRef);
        Assert.Equal("document:Kept", fromClosing.Landing.DocumentRef);
        var onlyLater = Assert.IsType<CloseRoute.Steered>(AgentDocuments.PlanClose([.. windows.Where(window => window.Title != "Kept")],
            "document:Closing", "document:Closing", ["document:Later"]));
        Assert.Equal("document:Later", onlyLater.Landing.DocumentRef);
    }

    [Fact]
    public void Only_a_landable_window_takes_the_focus()
    {
        // An assembly, a drawing, a part with external references or a shared activation name is not landable, even with nothing
        // pending of its own: the active assembly here is passed over.
        CloseWindow[] windows = [Window("Assembly", landable: false), Window("Pending", pending: true), Window("Closing")];

        var refused = Assert.IsType<CloseRoute.Refused>(AgentDocuments.PlanClose(windows, "document:Assembly", "document:Closing", []));
        Assert.Contains("'Pending'", refused.Reason, StringComparison.Ordinal);

        var steered = Assert.IsType<CloseRoute.Steered>(AgentDocuments.PlanClose([.. windows, Window("Part9")], "document:Assembly",
            "document:Closing", []));
        Assert.Equal("document:Part9", steered.Landing.DocumentRef);
    }

    [Fact]
    public void A_document_that_could_depend_on_a_pending_one_is_pending_too_to_the_end_of_the_chain()
    {
        // TopAssembly holds SubAssembly, which holds the hidden part that waits for a rebuild; Drawing shows TopAssembly. A document
        // with an unreadable reference, or one the references do not cover, depends on anything.
        string[] documents = ["Hidden", "SubAssembly", "TopAssembly", "Drawing", "Free", "Unread"];
        IReadOnlyCollection<string> Dependents(string target) => target switch
        {
            "Hidden" => ["SubAssembly"],
            "SubAssembly" => ["TopAssembly"],
            "TopAssembly" => ["Drawing"],
            _ => [],
        };
        bool Anything(string document) => document == "Unread";

        var pending = AgentDocuments.PendingClosure(documents, ["Hidden"], Dependents, Anything);

        Assert.Equal(["Drawing", "Hidden", "SubAssembly", "TopAssembly", "Unread"], pending.Order(StringComparer.Ordinal));
        Assert.Empty(AgentDocuments.PendingClosure(documents, [], Dependents, Anything));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_close_that_could_only_rebuild_another_part_is_refused(bool artifactPending)
    {
        CloseWindow[] windows = artifactPending
            ? [Window("Pending", pending: true), Window("Kept"), Window("Closing", pending: true)]
            : [Window("Pending", pending: true), Window("Closing")];

        var refused = Assert.IsType<CloseRoute.Refused>(AgentDocuments.PlanClose(windows, "document:Closing", "document:Closing", []));

        Assert.Contains("'Pending'", refused.Reason, StringComparison.Ordinal);
        Assert.Contains("not rebuilt", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_batch_is_refused_under_its_floor_rule_before_its_first_close_when_a_later_close_could_only_rebuild_another_part()
    {
        CloseWindow[] windows = [Window("Pending", pending: true), Window("First"), Window("Second")];

        // The first close can land on the second artifact; the second then has only the pending part left to activate.
        var error = Assert.Throws<IOException>(() => AgentDocuments.RequireClosableWithoutRebuild(windows, "document:Second",
            ["document:First", "document:Second"]));
        Assert.Contains("Nothing was closed", error.Message, StringComparison.Ordinal);
        Assert.Contains("'Second'", error.Message, StringComparison.Ordinal);
        Assert.Equal(SafetyRules.FloorCleanupRebuildsBystander, SafetyRules.RuleOf(error));

        AgentDocuments.RequireClosableWithoutRebuild([.. windows, Window("Kept")], "document:Second", ["document:First", "document:Second"]);
        AgentDocuments.RequireClosableWithoutRebuild([Window("First"), Window("Second")], "document:Second", ["document:First", "document:Second"]);
        // Closing the only other window leaves SolidWorks nothing but the pending part to activate.
        Assert.Throws<IOException>(() => AgentDocuments.RequireClosableWithoutRebuild([Window("Pending", pending: true), Window("Only")],
            "document:Only", ["document:Only"]));
    }
}

/// <summary>#66: the steered close against a stand-in SolidWorks that activates the window below a closed one and rebuilds a pending part it activates.</summary>
public sealed class CleanupCloseSteerTests
{
    private static AgentDocuments.CloseSteer Prepare(FakeSolidWorks session, string artifact, List<SwAgent.Core.Ipc.JobFinding>? findings = null,
        Func<string?>? busy = null, Func<bool>? inputHeld = null)
    {
        var (document, expected, references) = session.Prepare(artifact);
        return AgentDocuments.CloseSteer.Prepare(session.App, document, [], references, expected, busy ?? (() => null),
            () => session.Log.Add("requireHold"), inputHeld ?? (() => true), findings is null ? null : findings.Add);
    }

    [Fact]
    public Task A_steered_close_lands_on_a_kept_part_and_leaves_the_pending_active_part_unbuilt() => OnSta(() =>
    {
        var session = new FakeSolidWorks("Kept", "Closing", "Pending");
        session.Part("Pending").Status = 1;
        var findings = new List<SwAgent.Core.Ipc.JobFinding>();

        var steer = Prepare(session, "Closing", findings);
        Assert.Equal("Closing", session.Active);
        steer.Close(() => session.Log.Add("beginClose"));

        Assert.Equal("Kept", session.Active);
        Assert.Equal(106, session.Part("Pending").Stamp);
        Assert.Equal(1, session.Part("Pending").Status);
        Assert.Equal(["requireHold", "activate Kept", "activate Closing", "beginClose", "close Closing"], session.Log);
        Assert.Contains("waits for a rebuild", Assert.Single(findings, finding => finding.Kind == "cleanupFocusMoved").Detail, StringComparison.Ordinal);
    });

    [Fact]
    public Task Without_a_steer_the_same_close_activates_and_rebuilds_the_pending_part() => OnSta(() =>
    {
        // The stand-in reproduces #66: a plain close of the active part activates the window below it.
        var session = new FakeSolidWorks("Kept", "Pending", "Closing");
        session.Part("Pending").Status = 1;
        session.App.CloseDoc("Closing");
        Assert.Equal("Pending", session.Active);
        Assert.Equal(108, session.Part("Pending").Stamp);
    });

    [Fact]
    public Task With_nothing_pending_or_only_a_frozen_feature_pending_the_close_is_direct_and_activates_nothing() => OnSta(() =>
    {
        // A frozen feature's pending rebuild (status 2) is not done by an activation, so it does not count.
        var session = new FakeSolidWorks("Kept", "Closing", "Frozen");
        session.Part("Frozen").Status = 2;
        var busyAsked = false;

        Prepare(session, "Closing", busy: () => { busyAsked = true; return "Extrude"; }).Close(() => { });

        Assert.False(busyAsked);
        Assert.Equal(["close Closing"], session.Log);
    });

    [Fact]
    public Task A_busy_SolidWorks_is_not_steered_and_the_refusal_names_its_rule_when_no_landing_exists() => OnSta(() =>
    {
        var session = new FakeSolidWorks("Kept", "Closing", "Pending");
        session.Part("Pending").Status = 1;
        Assert.Throws<IOException>(() => Prepare(session, "Closing", busy: () => "Boss-Extrude (swCommands_Extrude, 1)"));
        Assert.Empty(session.Log);

        var alone = new FakeSolidWorks("Pending", "Closing");
        alone.Part("Pending").Status = 1;
        var refused = Assert.Throws<IOException>(() => Prepare(alone, "Closing"));
        Assert.Equal(SwAgent.Core.Safety.SafetyRules.FloorCleanupRebuildsBystander, SwAgent.Core.Safety.SafetyRules.RuleOf(refused));
        Assert.Empty(alone.Log);
    });

    [Fact]
    public Task Only_a_part_without_external_references_or_a_shared_name_is_landable_and_the_users_window_losing_the_focus_is_reported() => OnSta(() =>
    {
        // The active part has an external reference (not pending, not landable); an assembly, a frozen-only part and two parts
        // answering to the same name complete the session.
        var session = new FakeSolidWorks("Same", "Same.SLDPRT", "Assembly", "Frozen", "Pending", "Good", "Closing", "External");
        session.Part("Assembly").Type = 2;
        session.Part("Frozen").Status = 2;
        session.Part("Pending").Status = 1;
        session.Part("External").ExternalReferences = 1;
        var (_, _, references) = session.Prepare("Closing");

        var windows = AgentDocuments.ReadCloseWindows(session.App, references).ToDictionary(window => window.Title);

        Assert.False(windows["Same"].Landable);
        Assert.False(windows["Same"].UniqueName);
        Assert.True(windows["Same.SLDPRT"].Landable);
        Assert.False(windows["Assembly"].Landable);
        Assert.False(windows["External"].Landable);
        Assert.True(windows["External"].UniqueName);
        Assert.False(windows["Frozen"].PendingRebuild);
        Assert.True(windows["Frozen"].Landable);
        Assert.True(windows["Pending"].PendingRebuild);
        Assert.True(windows["Good"].Landable);

        var findings = new List<SwAgent.Core.Ipc.JobFinding>();
        Prepare(session, "Closing", findings).Close(() => { });
        var moved = Assert.Single(findings);
        Assert.Equal("External", moved.Path);
        Assert.Contains("cannot take the focus back", moved.Detail, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_failed_activation_activates_the_users_window_again_when_a_fresh_read_shows_that_is_safe() => OnSta(() =>
    {
        var session = new FakeSolidWorks("Pending", "Kept", "Closing", "External");
        session.Part("Pending").Status = 1;
        session.Part("External").ExternalReferences = 1;
        session.RefuseActivation = "Closing";
        var findings = new List<SwAgent.Core.Ipc.JobFinding>();

        Assert.Throws<IOException>(() => Prepare(session, "Closing", findings));

        Assert.Equal("External", session.Active);
        Assert.Equal(["requireHold", "activate Kept", "activate Closing", "activate External"], session.Log);
        Assert.Empty(findings);
        Assert.Equal(106, session.Part("Pending").Stamp);
    });

    [Theory]
    [InlineData("released", "input was released")]
    [InlineData("busy", "busy")]
    [InlineData("became-pending", "could rebuild it")]
    public Task A_failed_activation_leaves_the_focus_and_reports_it_when_activating_the_users_window_is_not_safe(string why, string detail) => OnSta(() =>
    {
        var session = new FakeSolidWorks("Pending", "Kept", "Closing", "External");
        session.Part("Pending").Status = 1;
        session.Part("External").ExternalReferences = 1;
        session.RefuseActivation = "Closing";
        var busyCalls = 0;
        if (why == "became-pending")
            session.OnRefused = () => session.Part("External").Status = 1;
        var findings = new List<SwAgent.Core.Ipc.JobFinding>();

        Assert.Throws<IOException>(() => Prepare(session, "Closing", findings,
            busy: () => why == "busy" && ++busyCalls > 1 ? "Sketch" : null, inputHeld: () => why != "released"));

        Assert.Equal("Kept", session.Active);
        Assert.DoesNotContain("activate External", session.Log);
        Assert.Contains(detail, Assert.Single(findings).Detail, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_close_that_SolidWorks_does_not_return_from_to_the_landing_is_reported() => OnSta(() =>
    {
        var session = new FakeSolidWorks("Other", "Kept", "Closing", "Pending");
        session.Part("Pending").Status = 1;
        // The landing is Other (the first part this cleanup keeps); SolidWorks hands the focus to Kept instead.
        session.NextAfterClose = "Kept";
        var findings = new List<SwAgent.Core.Ipc.JobFinding>();

        Prepare(session, "Closing", findings).Close(() => { });

        Assert.Equal("Kept", session.Active);
        Assert.Contains(findings, finding => finding.Kind == "cleanupFocusMoved" && finding.Detail.Contains("did not return to 'Other'", StringComparison.Ordinal));
    });

    private static async Task OnSta(Action action)
    {
        var outcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                outcome.SetResult();
            }
            catch (Exception error) { outcome.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await outcome.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Documents in z-order, the last one active. Closing a window activates the one below it; activating a part whose
    /// non-frozen features wait for a rebuild rebuilds it.</summary>
    private sealed class FakeSolidWorks
    {
        private readonly List<FakePart> _order;

        internal FakeSolidWorks(params string[] titles)
        {
            _order = [.. titles.Select(title => new FakePart(title))];
            App = SwAgent.Host.Tests.Support.StandIn.Create<SolidWorks.Interop.sldworks.ISldWorks>(
                ("GetDocuments", _ => _order.Select(part => (object)part.Model).ToArray()),
                ("get_ActiveDoc", _ => _order.Count == 0 ? null : _order[^1].Model),
                ("ActivateDoc3", args =>
                {
                    var title = (string)args[0]!;
                    Log.Add("activate " + title);
                    if (title == RefuseActivation)
                    {
                        OnRefused?.Invoke();
                        args[3] = 1;
                        return null;
                    }
                    var part = Part(title);
                    Bring(part);
                    args[3] = 0;
                    return part.Model;
                }),
                ("CloseDoc", args =>
                {
                    var part = Part((string)args[0]!);
                    Log.Add("close " + part.Title);
                    var index = _order.IndexOf(part);
                    _order.Remove(part);
                    // The window below the closed one takes the focus.
                    if (_order.Count != 0)
                        Bring(NextAfterClose is { } next ? Part(next) : _order[Math.Max(0, index - 1)]);
                    return null;
                }));
        }

        internal SolidWorks.Interop.sldworks.ISldWorks App { get; }
        internal List<string> Log { get; } = [];
        internal string? RefuseActivation { get; set; }
        internal Action? OnRefused { get; set; }
        internal string? NextAfterClose { get; set; }
        internal string? Active => _order.Count == 0 ? null : _order[^1].Title;

        internal FakePart Part(string title) => _order.Single(part => part.Title == title);

        internal (SwAgent.Core.Ipc.AgentDocumentState Document, IReadOnlySet<SwAgent.Core.Ipc.AgentDocumentState> Expected,
            AgentDocuments.IncomingReferenceMap References) Prepare(string artifact)
        {
            var inventory = AgentDocuments.Inventory(App);
            var references = AgentDocuments.IncomingReferenceMap.Build(App, new SwAgent.Host.Documents.UiDocumentScope(), CancellationToken.None);
            return (inventory.Single(state => state.Title == artifact), inventory.ToHashSet(), references);
        }

        private void Bring(FakePart part)
        {
            _order.Remove(part);
            _order.Add(part);
            part.Activated();
        }
    }

    private sealed class FakePart
    {
        internal FakePart(string title)
        {
            Title = title;
            Model = SwAgent.Host.Tests.Support.StandIn.Create<SolidWorks.Interop.sldworks.ModelDoc2>(
                ("GetTitle", _ => Title),
                ("GetPathName", _ => ""),
                ("GetType", _ => Type),
                ("get_Visible", _ => true),
                ("GetSaveFlag", _ => true),
                ("GetUpdateStamp", _ => Stamp),
                ("get_ConfigurationManager", _ => SwAgent.Host.Tests.Support.StandIn.Create<SolidWorks.Interop.sldworks.ConfigurationManager>(
                    ("get_ActiveConfiguration", _ => SwAgent.Host.Tests.Support.StandIn.Create<SolidWorks.Interop.sldworks.Configuration>(
                        ("get_Name", _ => "Default"))))),
                ("get_Extension", _ => SwAgent.Host.Tests.Support.StandIn.Create<SolidWorks.Interop.sldworks.ModelDocExtension>(
                    ("get_NeedsRebuild2", _ => Status),
                    ("ListExternalFileReferencesCount", _ => ExternalReferences),
                    ("GetDependencies", _ => Array.Empty<string>()))));
        }

        internal string Title { get; }
        internal SolidWorks.Interop.sldworks.ModelDoc2 Model { get; }
        internal int Stamp { get; set; } = 106;

        /// <summary>NeedsRebuild2: 1 non-frozen features wait, 2 only frozen ones.</summary>
        internal int Status { get; set; }
        internal int Type { get; set; } = 1;
        internal int ExternalReferences { get; set; }

        internal void Activated()
        {
            if ((Status & 1) == 0)
                return;
            Status &= ~1;
            Stamp += 2;
        }
    }
}
