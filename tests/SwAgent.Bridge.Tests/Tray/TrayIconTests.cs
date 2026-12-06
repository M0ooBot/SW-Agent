using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Tray;

/// <summary>
/// The real tray icon over a bridge of fake workers: shown with SW-Agent's icon, the test instance's name kept in its text
/// (SPEC/02 §14), and the log saying what Windows did with it (`tray.shown`). Opt-in (SWAGENT_TRAY_LIVE=1, set in CI and
/// by hand): the icon belongs to the test host, and Windows keeps a record of it per executable path for good (Settings
/// > Other system tray icons), one more for every build folder a check.cmd run would use.
/// </summary>
public sealed class TrayIconTests
{
    private static bool Live => Environment.GetEnvironmentVariable("SWAGENT_TRAY_LIVE") == "1";

    [Fact]
    public void Closing_the_input_notice_requests_release_and_waits_for_the_worker_to_remove_it()
    {
        OnSta(() =>
        {
            var requests = 0;
            var closed = false;
            var notice = new ReleaseInputNotification("Test", DateTimeOffset.UtcNow.AddSeconds(45), () =>
            {
                requests++;
                return Task.FromResult(true);
            }, () => Task.FromResult<string?>(null));
            notice.Closed += (_, _) => closed = true;
            try
            {
                notice.Close();
                notice.Close();
                Assert.Equal(1, requests);
                Assert.False(closed);
            }
            finally
            {
                notice.Dismiss();
            }
            Assert.True(closed);
        });
    }

    [Fact]
    public async Task The_safety_mode_menu_lists_session_allowances_and_Revoke_ends_one()
    {
        // SPEC/11 §8.3: each allowance in force is a Revoke item under the modes; none adds nothing.
        Assert.SkipUnless(Live, "Puts a real icon in the notification area: set SWAGENT_TRAY_LIVE=1 to run it (CI does).");
        await using var bridge = await BridgeUnderTest.StartAsync();
        OnSta(() =>
        {
            using var tray = new TrayIcon(bridge.Host, "allowances-" + Guid.NewGuid().ToString("N")[..8], () => { }, bridge.Log);
            var submenu = tray.NotifyIcon.ContextMenuStrip!.Items.OfType<System.Windows.Forms.ToolStripMenuItem>()
                .Single(item => item.Text?.StartsWith("Safety mode", StringComparison.Ordinal) == true);
            tray.FillAllowances();
            Assert.Equal(3, submenu.DropDownItems.Count);

            var allowance = bridge.Host.Allowances.Grant("tray-session", "Claude Code", [SwAgent.Core.Safety.SafetyRules.ScopeStepEquations], "c_01JD0000000000000000000000")!;
            tray.FillAllowances();
            var items = submenu.DropDownItems.Cast<System.Windows.Forms.ToolStripItem>().ToArray();
            Assert.Equal(6, items.Length);
            Assert.IsType<System.Windows.Forms.ToolStripSeparator>(items[3]);
            Assert.False(items[4].Enabled);
            Assert.StartsWith($"Revoke · Claude Code ({SwAgent.Bridge.Mcp.AgentSession.SessionRef("tray-session")}) · scope.step-equations · until ", items[5].Text, StringComparison.Ordinal);
            Assert.Equal(TrayIcon.AllowanceItemText(allowance), items[5].Text);
            items[5].PerformClick();
            Assert.Empty(bridge.Host.Allowances.Current());
            tray.FillAllowances();
            Assert.Equal(3, submenu.DropDownItems.Count);
        });
    }

    [Fact]
    public async Task The_icon_is_shown_with_its_name_and_icon_and_the_log_says_where_Windows_shows_it()
    {
        Assert.SkipUnless(Live, "Puts a real icon in the notification area: set SWAGENT_TRAY_LIVE=1 to run it (CI does).");
        await using var bridge = await BridgeUnderTest.StartAsync();
        OnSta(() =>
        {
            using (var tray = new TrayIcon(bridge.Host, "traytest", () => { }, bridge.Log))
            {
                var icon = tray.NotifyIcon;
                Assert.True(icon.Visible);
                Assert.StartsWith("SW-Agent (traytest) · Guarded mode: ", icon.Text, StringComparison.Ordinal);
                Assert.StartsWith("SW-Agent (traytest): ", icon.ContextMenuStrip!.Items[0].Text, StringComparison.Ordinal);
                using (var image = icon.Icon!.ToBitmap())
                    TrayIconImageTests.AssertNode(image.GetPixel(image.Width / 2, image.Height / 2)); // SW-Agent's icon, not the stock one
                // WinForms still keeps the icon's window and id where TrayPresence reads them.
                Assert.NotNull(TrayPresence.Identity(icon));
                if (BridgeNative.HasNotificationArea())
                {
                    Assert.Equal(TrayPlace.Present, TrayPresence.Find(icon).Place);
                    Assert.Contains(bridge.Log.Lines, l => l.StartsWith("tray.shown \"SW-Agent (traytest)\" ", StringComparison.Ordinal));
                    icon.Visible = false;
                    Assert.Equal(TrayPlace.Absent, TrayPresence.Find(icon).Place); // the check tells a missing icon apart
                }
                else
                {
                    // No taskbar (a service session): absent, and checked again later.
                    Assert.Contains(bridge.Log.Lines, l => l.StartsWith("tray.notShown \"SW-Agent (traytest)\": not in the notification area yet ", StringComparison.Ordinal));
                }
            }
        });
    }

    [Theory]
    [InlineData("Release input", false)]
    [InlineData("Stop now", true)]
    public async Task The_live_holdoff_menu_controls_the_exact_running_job(string action, bool stopped)
    {
        Assert.SkipUnless(Live, "Set SWAGENT_TRAY_LIVE=1 to exercise the live tray and input-hold window.");
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InlineWindow = TimeSpan.FromMilliseconds(150),
            KillEnabled = true,
        });
        await using var client = await bridge.ConnectAsync();
        var (pending, submitError) = await client.CallAsync("sw_query", new { code = "holdoff" });
        Assert.False(submitError, pending.ToJsonString());
        var id = pending["id"]!.GetValue<string>();
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().HoldOffDeadline is not null,
            TimeSpan.FromSeconds(5), "the worker's input hold-off");
        OnSta(() =>
        {
            using var tray = new TrayIcon(bridge.Host, "holdoff-" + Guid.NewGuid().ToString("N")[..8], () => { }, bridge.Log);
            var items = tray.NotifyIcon.ContextMenuStrip!.Items.Cast<System.Windows.Forms.ToolStripItem>().ToArray();
            var release = items.Single(item => item.Text == "Release input");
            var stop = items.Single(item => item.Text == "Stop now");
            Assert.True(release.Available && release.Enabled);
            Assert.True(stop.Available && stop.Enabled);
            (action == "Release input" ? release : stop).PerformClick();
        });

        var (reply, error) = await client.CallAsync("sw_change", new { id, waitSeconds = 5 });
        Assert.Equal(stopped, error);
        if (stopped)
            Assert.Equal("cancelled", reply["error"]!["code"]!.GetValue<string>());
        else
            Assert.Equal("job continued after release", reply["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_named_windows_menu_stops_a_real_worker_and_recovers_without_solidworks()
    {
        var worker = Environment.GetEnvironmentVariable("SWAGENT_TEST_REAL_TRAY_WORKER");
        Assert.SkipUnless(Live && !string.IsNullOrWhiteSpace(worker),
            "Set SWAGENT_TRAY_LIVE=1 and SWAGENT_TEST_REAL_TRAY_WORKER to the checked Debug Host executable.");
        Assert.True(Path.IsPathFullyQualified(worker!));
        Assert.True(File.Exists(worker));
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            KillEnabled = true,
            AllowedOnly = [],
            Supervisor = options => options with { Launch = new WorkerLaunch(worker!, ["--test-sleep-job"]) },
        });
        await using var client = await bridge.ConnectAsync();
        var initial = bridge.Host.Supervisor.Snapshot().WorkerPid;
        Assert.NotNull(initial);
        var outstanding = client.CallAsync("test_sleep", new { seconds = 120 });
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot().RunningJob is not null,
            TimeSpan.FromSeconds(5), "the real worker's quiet job");

        ClickStop(bridge, "real-tray-stop");

        var (reply, error) = await outstanding.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.True(error, reply.ToJsonString());
        Assert.Equal("cancelled", reply["error"]!["code"]!.GetValue<string>());
        Assert.Contains("stopped from the tray", reply["error"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        await FakeWorkers.Until(() => bridge.Host.Supervisor.Snapshot() is { State: BridgeState.Ready, WorkerPid: { } current } &&
            current != initial, TimeSpan.FromSeconds(15), "the replacement real worker");
        Assert.Contains(bridge.Log.Lines, line => line.Contains("worker.stopNow", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stop_now_rolls_back_a_real_already_admitted_packaged_write_and_the_next_writer_can_finish()
    {
        var worker = Environment.GetEnvironmentVariable("SWAGENT_TEST_REAL_TRAY_WORKER");
        var shim = Environment.GetEnvironmentVariable("SWAGENT_TEST_REAL_TRAY_SHIM");
        var zip = Environment.GetEnvironmentVariable("SWAGENT_TEST_REAL_TRAY_PACKAGE");
        var directory = Environment.GetEnvironmentVariable("SWAGENT_TEST_REAL_TRAY_EVIDENCE");
        var generation = Environment.GetEnvironmentVariable("SWAGENT_TEST_REAL_TRAY_GENERATION");
        Assert.SkipUnless(Live && new[] { worker, shim, zip, directory, generation }.All(value => !string.IsNullOrWhiteSpace(value)),
            "Provide opt-in Debug Host/shim, verified package, new evidence directory and exact SolidWorks PID@start.");
        Assert.True(Endpoints.TryParseInstance(generation, out var sw));
        Assert.All(new[] { worker, shim, zip }, path => Assert.True(Path.IsPathFullyQualified(path!) && File.Exists(path)));
        Assert.True(Path.IsPathFullyQualified(directory!));
        Assert.False(Path.Exists(directory));
        var output = Directory.CreateDirectory(Path.Combine(directory!, "output")).FullName;
        var instance = "stop-proof-" + Guid.NewGuid().ToString("N")[..12];
        var data = DataRoot.ForCurrentUser(instance);
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            ExistingDataRoot = data,
            Instance = instance,
            KillEnabled = true,
            TestJobs = true,
            InlineWindow = TimeSpan.FromMilliseconds(150),
            AllowedOnly = [new(sw.Pid, sw.Start)],
            BeforeStart = root =>
            {
                var verified = PackageVerifier.Verify(root, zip!, null, BuiltKit.Version, VerifierLimits.Default);
                var store = new KnowledgeStore(root, KnowledgePin.Compiled, BuiltKit.Version, new MemoryLog());
                store.Install(verified.Folder, verified.Package.Version, CurrentState.Empty, null, verified.Package.PackageJsonSha256);
            },
            Supervisor = options => options with
            {
                Launch = new WorkerLaunch(worker!, ["--instance", instance, "--test-delay-work", "15"]),
            },
        });
        var cancel = TestContext.Current.CancellationToken;
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Command = shim!,
            Arguments = ["--instance", instance, "--caller", "windows"],
        }), cancellationToken: cancel);
        var status = await Call("sw_status", []);
        Assert.Equal(sw.Pid, (int?)status["solidWorks"]?["pid"]);
        Assert.Equal(sw.Start, DateTimeOffset.Parse((string)status["solidWorks"]!["started"]!, CultureInfo.InvariantCulture));
        await RequireEmpty();
        var fixture = await FinishJob(await Call("test_job", new()
        {
            ["what"] = "undoProbe",
            ["args"] = new { action = "prepare", pid = sw.Pid, fixtureRun = "20261119-031926-spike02" },
            ["timeoutSeconds"] = 75,
        }));
        Assert.True((bool?)fixture["ok"], fixture.ToJsonString());
        var source = Path.Combine((string)fixture["value"]!["folder"]!, "dimension" + ClosedPartExtension);
        var before = await Measure();
        const string leaf = "tray-stop.step";
        var first = await Export(leaf);
        Assert.True((bool?)first["ok"], first.ToJsonString());
        var id = (string)first["id"]!;
        await FakeWorkers.Until(() => bridge.Host.Changes.Active() is { Stage: ChangeStage.Acting, Id: var held } && held == id,
            TimeSpan.FromSeconds(10), "the real write to reach durable Acting");
        var active = bridge.Host.Changes.Find(id)!;
        Assert.DoesNotContain(active.Stages, stage => stage.Stage == ChangeStage.Confirming);
        var approved = WriteActRequest.Parse(active.Approval!.Value);
        var beforeWorker = bridge.Host.Supervisor.Snapshot().WorkerPid;
        Assert.NotNull(beforeWorker);
        Assert.True(File.Exists(Path.Combine(data.BackupsDir, id, "manifest.json")));

        ClickStop(bridge, instance);
        var stopped = await Poll(id);
        Assert.Equal("cancelled", (string?)stopped["error"]?["code"]);
        Assert.Equal("restored", (string?)stopped["outcome"]);
        Assert.Equal("restored", (string?)stopped["recovery"]?["stage"]);
        Assert.Equal(approved.Plan.SourceState.Sha256, (string?)stopped["recovery"]?["sourceBackup"]?["sha256"], ignoreCase: true);
        Assert.False(File.Exists(Path.Combine(output, leaf)));
        Assert.Null(bridge.Host.Changes.SlotStatus);
        Assert.NotEqual(beforeWorker, bridge.Host.Supervisor.Snapshot().WorkerPid);
        Assert.True(JsonNode.DeepEquals(before, await Measure()));

        var next = await FinishJob(await Export("next-writer.step"));
        Assert.True((bool?)next["ok"], next.ToJsonString());
        Assert.Equal("verified", (string?)next["stage"]);
        Assert.True(File.Exists(Path.Combine(output, "next-writer.step")));
        var after = await Call("sw_status", []);
        await RequireEmpty();
        Assert.Equal(sw.Pid, (int?)after["solidWorks"]?["pid"]);
        Assert.Contains(bridge.Log.Lines, line => line.Contains("worker.stopNow", StringComparison.Ordinal));
        var evidence = new JsonObject
        {
            ["residualEvidenceDataRoot"] = data.Root,
            ["beforeWorker"] = beforeWorker,
            ["afterWorker"] = bridge.Host.Supervisor.Snapshot().WorkerPid,
            ["stopped"] = stopped,
            ["nextWriter"] = next,
            ["sourceBefore"] = before,
            ["finalStatus"] = after,
        };
        await File.WriteAllTextAsync(Path.Combine(directory!, "result.json"),
            evidence.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancel);
        await File.WriteAllLinesAsync(Path.Combine(directory!, "bridge.log"), bridge.Log.Lines, cancel);

        Task<JsonObject> Export(string fileName) => Call("sw_run_script", new()
        {
            ["id"] = "export-closed-step-ap214",
            ["params"] = new { targets = new[] { source }, output, fileName },
        });

        async Task RequireEmpty()
        {
            var result = await FinishJob(await Call("sw_query", new() { ["code"] = "OpenDocuments()" }));
            Assert.Empty(result["value"]!.AsArray());
        }

        async Task<JsonNode> Measure()
        {
            var code = "return Kit.Read.MassProperties(" + JsonSerializer.Serialize(source) + ");";
            var result = await FinishJob(await Call("sw_query", new() { ["code"] = code }));
            return result["value"]!.DeepClone();
        }

        async Task<JsonObject> FinishJob(JsonObject firstReply)
        {
            return (bool?)firstReply["pending"] == true ? await Poll((string)firstReply["id"]!) : firstReply;
        }

        async Task<JsonObject> Poll(string id)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(50));
            while (true)
            {
                limit.Token.ThrowIfCancellationRequested();
                var reply = await Call("sw_change", new() { ["id"] = id, ["waitSeconds"] = 2 });
                if ((bool?)reply["pending"] != true)
                    return reply;
            }
        }

        async Task<JsonObject> Call(string tool, Dictionary<string, object?> arguments)
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: cancel);
            return JsonNode.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text)!.AsObject();
        }
    }

    private const string ClosedPartExtension = "." + "SLDPRT";

    private static void ClickStop(BridgeUnderTest bridge, string instance) => OnSta(() =>
    {
        using var tray = new TrayIcon(bridge.Host, instance, () => { }, bridge.Log);
        var items = tray.NotifyIcon.ContextMenuStrip!.Items;
        Assert.StartsWith($"SW-Agent ({instance}): ", items[0].Text, StringComparison.Ordinal);
        var stop = items.Cast<System.Windows.Forms.ToolStripItem>().Single(item => item.Text == "Stop now");
        Assert.True(stop.Available);
        Assert.True(stop.Enabled);
        stop.PerformClick();
    });

    [Fact]
    public void A_path_under_a_known_folder_is_read_back_as_Explorer_records_it()
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        Assert.Equal(Path.Combine(system, "explorer.exe"), TrayPresence.ExpandKnownFolder(@"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\explorer.exe"), ignoreCase: true);
        Assert.Equal(@"C:\Tools\SwAgent.Bridge.exe", TrayPresence.ExpandKnownFolder(@"C:\Tools\SwAgent.Bridge.exe"));
        Assert.Equal(@"{not a guid}\x.exe", TrayPresence.ExpandKnownFolder(@"{not a guid}\x.exe"));
    }

    private static void OnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
#pragma warning disable CA1031 // rethrown on the test's thread
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
