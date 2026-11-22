using System.Globalization;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Worker;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Bridge.Tests;

public sealed class ScopedWriteClaimTests
{
    [Fact]
    public async Task The_file_gate_reconciles_script_claims_with_its_scoped_output()
    {
        var worker = Environment.GetEnvironmentVariable("SWAGENT_TEST_CLAIM_WORKER");
        var generation = Environment.GetEnvironmentVariable("SWAGENT_TEST_CLAIM_GENERATION");
        var directory = Environment.GetEnvironmentVariable("SWAGENT_TEST_CLAIM_OUTPUT");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(worker) && !string.IsNullOrWhiteSpace(generation) &&
            !string.IsNullOrWhiteSpace(directory), "Provide an opt-in Debug Host, output folder and exact disposable SolidWorks PID@start.");
        Assert.True(Endpoints.TryParseInstance(generation, out var sw));
        Assert.True(Path.IsPathFullyQualified(worker!) && File.Exists(worker));
        Assert.True(Path.IsPathFullyQualified(directory!) && !Path.Exists(directory));
        var output = Directory.CreateDirectory(directory!).FullName;
        var instance = "claim-proof-" + Guid.NewGuid().ToString("N")[..12];
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            InstallPackage = false,
            ExistingDataRoot = DataRoot.ForCurrentUser(instance),
            Instance = instance,
            TestJobs = true,
            AllowedOnly = [new(sw.Pid, sw.Start)],
            WriteApprovalPresenter = new TestApproval(),
            Supervisor = options => options with { Launch = new WorkerLaunch(worker!, ["--instance", instance]) },
        });
        await using var client = await bridge.ConnectAsync();
        var (status, _) = await client.CallAsync("sw_status", new { detail = "full" });
        Assert.Equal(sw.Pid, (int?)status["solidWorks"]?["pid"]);
        Assert.Equal(sw.Start, DateTimeOffset.Parse((string)status["solidWorks"]!["started"]!, CultureInfo.InvariantCulture));
        var open = await Complete(await Call("sw_query", new { code = "OpenDocuments().Count" }));
        Assert.True((bool?)open["ok"], open.ToJsonString());
        Assert.Equal(0, (int?)open["value"]);
        var fixture = await Complete(await Call("test_job", new
        {
            what = "undoProbe",
            args = new { action = "prepare", pid = sw.Pid, fixtureRun = "20261119-031926-spike02" },
            timeoutSeconds = 75,
        }));
        Assert.True((bool?)fixture["ok"], fixture.ToJsonString());
        var source = Path.Combine((string)fixture["value"]!["folder"]!, "dimension.SLDPRT");

        var failed = await Export("failed.step", """ctx.Failed(destination, "script reported failure after staging");""");
        Assert.False((bool?)failed["ok"], failed.ToJsonString());
        Assert.Contains("script reported failure after staging", failed.ToJsonString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(output, "failed.step")));

        var outOfScope = await Export("outside-claim.step", """ctx.Wrote(Path.Combine(ctx.Params.GetFolder("output"), "not-approved.step"));""");
        Assert.False((bool?)outOfScope["ok"], outOfScope.ToJsonString());
        Assert.Contains("not-approved.step", outOfScope.ToJsonString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(output, "outside-claim.step")));
        Assert.False(File.Exists(Path.Combine(output, "not-approved.step")));

        var verified = await Export("verified.step", """
            ctx.Wrote(destination);
            ctx.Skipped(ctx.Params.GetFiles("targets")[0], "only export was requested");
            """);
        Assert.True((bool?)verified["ok"], verified.ToJsonString());
        Assert.Contains("only export was requested", verified.ToJsonString(), StringComparison.Ordinal);
        var published = Path.Combine(output, "verified.step");
        Assert.True(File.Exists(published));

        var prior = await File.ReadAllBytesAsync(published, TestContext.Current.CancellationToken);
        var falseCreate = await Export("verified.step", "ctx.Wrote(destination);");
        Assert.False((bool?)falseCreate["ok"], falseCreate.ToJsonString());
        Assert.Contains("outside its approved creation scope", falseCreate.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(prior, await File.ReadAllBytesAsync(published, TestContext.Current.CancellationToken));

        var replacement = await Export("verified.step", "ctx.Modified(destination);");
        Assert.True((bool?)replacement["ok"], replacement.ToJsonString());
        Assert.Contains("reportedModification", replacement.ToJsonString(), StringComparison.Ordinal);
        var sibling = Path.Combine(output, "independent.txt");
        await File.WriteAllTextAsync(sibling, "before", TestContext.Current.CancellationToken);
        var watchedFailure = Export("watched-failure.step", """
            System.Threading.Thread.Sleep(3000);
            ctx.Failed(destination, "primary watched failure");
            """);
        await FakeWorkers.Until(() => bridge.Host.Changes.Active() is { Stage: ChangeStage.Acting },
            TimeSpan.FromSeconds(10), "the declared job to begin with the output watch armed");
        await File.WriteAllTextAsync(sibling, "third-party change", TestContext.Current.CancellationToken);
        var partial = await watchedFailure;
        Assert.Equal("partial", (string?)partial["outcome"]);
        Assert.Equal("restored", (string?)partial["recovery"]?["stage"]);
        Assert.Equal("approved destinations", (string?)partial["restoreScope"]);
        Assert.Contains("primary watched failure", (string?)partial["interruption"]?["error"]?["message"], StringComparison.Ordinal);
        var unresolved = Assert.IsType<JsonArray>(partial["unreconciledFindings"]);
        Assert.Contains(unresolved, finding => Path.GetFileName((string?)finding?["path"]) == "independent.txt");
        Assert.Contains(Assert.IsType<JsonArray>(partial["interruption"]?["findings"]), finding =>
            (string?)finding?["kind"] == "changedDuringJob" && Path.GetFileName((string?)finding?["path"]) == "independent.txt");
        Assert.Equal("third-party change", await File.ReadAllTextAsync(sibling, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(output, "watched-failure.step")));

        var clean = await Complete(await Call("sw_query", new { code = "OpenDocuments().Count" }));
        Assert.Equal(0, (int?)clean["value"]);

        async Task<JsonObject> Call(string tool, object args)
        {
            var (result, _) = await client.CallAsync(tool, args);
            return result;
        }
        async Task<JsonObject> Export(string leaf, string report)
        {
            const string body = """
                var destination = Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName"));
                Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], destination);
                """;
            return await Complete(await Call("sw_run_snippet", new
            {
                purpose = "Scoped write claim regression on a disposable part.",
                code = body + "\n" + report,
                effects = "writes-new-files",
                targets = new[] { source },
                outputFolder = output,
                @params = new { fileName = leaf },
            }));
        }
        async Task<JsonObject> Complete(JsonObject result)
        {
            for (var attempt = 0; (bool?)result["pending"] == true && attempt < 30; attempt++)
                result = await Call("sw_change", new { id = (string)result["id"]!, waitSeconds = 2 });
            Assert.NotEqual(true, (bool?)result["pending"]);
            return result;
        }
    }

    private sealed class TestApproval : IWriteApprovalPresenter
    {
        public Task<bool> PresentAsync(WriteApproval approval, CancellationToken cancellationToken)
        {
            Assert.Equal("Scoped write claim regression on a disposable part.", approval.Purpose);
            return Task.FromResult(true);
        }
    }
}
