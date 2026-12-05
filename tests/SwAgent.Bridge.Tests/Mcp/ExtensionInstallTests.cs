using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Tests.Shared;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Mcp;

public sealed class ExtensionInstallTests
{
    internal const string Repository = "test-owner/extension-releases";
    internal const string Source = "https://github.com/" + Repository + "/releases/tag/v1.0.0";

    [Theory]
    [InlineData(null, true)]
    [InlineData("desktop framework", false)]
    public async Task ConsoleAndTrayVerifierAgreeOnTheSameZip(string? fault, bool accepted)
    {
        using var root = new FixtureFolder();
        var zip = Path.Combine(root.Path, "echo.swext.zip");
        File.WriteAllBytes(zip, BuildZip("1.0.0", fault));
        var consoleTree = Path.Combine(root.Path, "offline");
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "packaging-harness", "SwAgent.Extensions.Packaging.Harness.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "--report", zip, consoleTree })
            info.ArgumentList.Add(argument);

        using var console = Process.Start(info) ?? throw new InvalidOperationException("Could not start the packaging console.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var output = console.StandardOutput.ReadToEndAsync(deadline.Token);
        var errors = console.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await console.WaitForExitAsync(deadline.Token);
            Assert.True(console.ExitCode == 0, await errors);
        }
        finally
        {
            if (!console.HasExited)
            {
                console.Kill(entireProcessTree: true);
                await console.WaitForExitAsync(CancellationToken.None);
            }
        }

        var response = JsonElement.Parse(await output);
        var consoleFrameworks = response.GetProperty("Frameworks").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains("Microsoft.NETCore.App.deps.json", consoleFrameworks);
        Assert.DoesNotContain("Microsoft.WindowsDesktop.App.deps.json", consoleFrameworks);
        var trayFrameworks = Assert.IsType<string>(AppContext.GetData("APP_CONTEXT_DEPS_FILES"))
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(Path.GetFileName);
        Assert.Contains("Microsoft.WindowsDesktop.App.deps.json", trayFrameworks);

        var offline = response.GetProperty("Report").Deserialize<PackageReport>();
        Assert.NotNull(offline);
        var tray = ExtensionPackageVerifier.Inspect(zip, Path.Combine(root.Path, "tray"), null, []);
        Assert.Equal(accepted, tray.Accepted);
        Assert.True(JsonElement.DeepEquals(StableReport(tray), StableReport(offline)));
        if (accepted)
            Assert.Equal(Path.Combine(tray.ExtractedRoot, "frontend", "echo.exe"), tray.FrontEndCommand[0]);
        else
            Assert.Contains(tray.Problems, problem => problem.Code == "worker" &&
                problem.Message.Contains("PresentationFramework", StringComparison.Ordinal));

        static JsonElement StableReport(PackageReport report) => JsonSerializer.SerializeToElement(new
        {
            report.Accepted,
            report.Id,
            report.Version,
            report.ExtensionApi,
            report.Sha256,
            FrontEndCommand = report.FrontEndCommand.Select((argument, index) =>
                index == 0 ? Path.GetRelativePath(report.ExtractedRoot, argument) : argument),
            report.Tools,
            report.Problems,
        });
    }

    [Fact]
    public void IndependentPackageProblemsAreReportedTogether()
    {
        using var root = new FixtureFolder();
        var zip = Path.Combine(root.Path, "echo.swext.zip");
        File.WriteAllBytes(zip, BuildZip("1.0.0", "missing type"));
        var report = ExtensionPackage.Verify(zip, new(Path.Combine(root.Path, "offline"),
            Installed: [new("other", "echo_")]));
        Assert.False(report.Accepted);
        Assert.Equal("echo", report.Id);
        Assert.Contains(report.Problems, issue => issue.Code == "prefix" && issue.Path == "extension.json");
        Assert.Contains(report.Problems, issue => issue.Code == "worker" && issue.Path == "worker/Echo.Worker.dll");
    }

    [Fact]
    public void SemanticManifestRefusalsKeepIdentityAndReportIndependentFailures()
    {
        using var root = new FixtureFolder();
        var zip = Path.Combine(root.Path, "echo.swext.zip");
        File.WriteAllBytes(zip, BuildZip("1.0.0", "manifest faults"));
        var report = ExtensionPackage.Verify(zip, new(Path.Combine(root.Path, "offline"),
            Installed: [new("other", "echo_")]));
        Assert.False(report.Accepted);
        Assert.Equal("echo", report.Id);
        Assert.Equal("1.0.0", report.Version);
        Assert.Equal(99, report.ExtensionApi);
        Assert.Contains(report.Problems, issue => issue.Code == "manifest" && issue.Message.Contains("Unsupported extension API 99", StringComparison.Ordinal));
        Assert.Contains(report.Problems, issue => issue.Code == "manifest" && issue.Message.Contains("startupSeconds", StringComparison.Ordinal));
        Assert.Contains(report.Problems, issue => issue.Code == "prefix");
        Assert.Contains(report.Problems, issue => issue.Code == "tools");
        Assert.Single(report.Problems, issue => issue.Code == "worker");
        Assert.Empty(report.FrontEndCommand);
    }

    [Theory]
    [InlineData("package.json", "inventory")]
    [InlineData("extension.json", "manifest")]
    public void RequiredJsonSlotMustBeAnOrdinaryFile(string member, string code)
    {
        using var root = new FixtureFolder();
        var zip = Path.Combine(root.Path, "echo.swext.zip");
        File.WriteAllBytes(zip, BuildZip("1.0.0", member + " directory"));
        var report = ExtensionPackage.Verify(zip, new(Path.Combine(root.Path, "offline")));
        Assert.False(report.Accepted);
        Assert.Null(report.Id);
        Assert.Null(report.Version);
        Assert.NotNull(report.Sha256);
        Assert.True(Directory.Exists(Path.Combine(report.ExtractedRoot, member)));
        var problem = Assert.Single(report.Problems);
        Assert.Equal(code, problem.Code);
        Assert.Equal(member, problem.Path);
        Assert.Contains("ordinary JSON file", problem.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("string value")]
    [InlineData("property name")]
    public void InvalidSurrogateEscapeIsAContentRefusal(string location)
    {
        using var root = new FixtureFolder();
        var zip = Path.Combine(root.Path, "echo.swext.zip");
        File.WriteAllBytes(zip, BuildZip("1.0.0", "invalid " + location));
        var report = ExtensionPackage.Verify(zip, new(Path.Combine(root.Path, "offline")));
        Assert.False(report.Accepted);
        var problem = Assert.Single(report.Problems);
        Assert.Equal("tools", problem.Code);
        Assert.Equal("tools.json", problem.Path);
        Assert.Contains("invalid JSON string", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingArchiveIsAnIoFault()
    {
        using var root = new FixtureFolder();
        Assert.Throws<FileNotFoundException>(() => ExtensionPackage.Verify(
            Path.Combine(root.Path, "absent.zip"), new(Path.Combine(root.Path, "offline"))));
    }

    [Theory]
    [InlineData("wrong digest", "SHA-256")]
    [InlineData("unlisted", "unlisted")]
    [InlineData("traversal", "path rule")]
    [InlineData("prefix", "clashes")]
    [InlineData("reserved prefix", "reserved")]
    [InlineData("description", "2,048")]
    [InlineData("name", "32 characters")]
    [InlineData("read-only mismatch", "readOnlyHint")]
    [InlineData("missing type", "IExtensionJob")]
    [InlineData("native", "native.dll")]
    [InlineData("extra worker file", "worker/notes.txt")]
    [InlineData("shared", "shadows")]
    [InlineData("desktop framework", "shadows")]
    [InlineData("wrong publisher", "release owner")]
    [InlineData("API", "Unsupported extension API 99")]
    public async Task BadReleaseNeverBecomesAnInstallOffer(string fault, string reason)
    {
        using var root = new FixtureFolder();
        await using var feed = FakeKnowledgeFeed.Start(Repository);
        using var http = new HttpClient(new LoopbackGitHub(feed.Url));
        var manager = new ExtensionManagement(root.Path, (_, _) => Task.CompletedTask, http);
        if (fault == "prefix")
        {
            feed.Latest = Release("1.0.0", BuildZip("1.0.0"));
            using var initial = await manager.PrepareAsync(Source, false, null, TestContext.Current.CancellationToken);
            await manager.ApplyAsync(Assert.IsType<PendingExtension>(initial), TestContext.Current.CancellationToken);
        }
        feed.Latest = Release("1.0.0", BuildZip("1.0.0", fault), fault);
        var failure = await Record.ExceptionAsync(() => manager.PrepareAsync(Source, false, null, TestContext.Current.CancellationToken));
        Assert.NotNull(failure);
        Assert.Contains(reason, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(fault == "prefix" ? 1 : 0, manager.Read().Extensions.Length);
        Assert.Empty(Directory.GetDirectories(Path.Combine(root.Path, "extensions", ".staging")));
    }

    [Fact]
    public async Task AcceptedReleaseUpdatesRollsBackAndRemovesWithoutTouchingData()
    {
        using var root = new FixtureFolder();
        await using var feed = FakeKnowledgeFeed.Start(Repository);
        using var http = new HttpClient(new LoopbackGitHub(feed.Url));
        var cancel = TestContext.Current.CancellationToken;
        var recycled = new List<string>();
        var stopped = new List<string>();
        var recycleBlocked = false;
        var manager = new ExtensionManagement(root.Path, (id, _) =>
        {
            if (recycleBlocked)
                throw new IOException("Fixture worker could not recycle.");
            recycled.Add(id);
            return Task.CompletedTask;
        }, http)
        {
            StopFrontend = (id, _) =>
            {
                stopped.Add(id);
                return Task.CompletedTask;
            },
        };
        var changes = 0;
        manager.Changed += () => changes++;
        feed.Latest = Release("1.0.0", BuildZip("1.0.0"));
        using (var offer = Assert.IsType<PendingExtension>(await manager.PrepareAsync(Source, false, null, cancel)))
        {
            Assert.Equal(Source, offer.Package.Source);
            Assert.Empty(manager.Read().Extensions);
            await manager.ApplyAsync(offer, cancel);
            var installed = Assert.Single(manager.Read().Extensions);
            Assert.True(installed.Enabled);
            Assert.Equal(offer.Package.Digest, installed.Digest);
            ExtensionPackageVerifier.ValidateInstalled(manager.Folder(installed), installed);
            Assert.Equal(["Echo.Worker.dll"], installed.WorkerHashes.Keys);
        }
        recycleBlocked = true;
        var recycleWarning = await manager.SetEnabledAsync("echo", false, cancel);
        Assert.Contains("before enabling", recycleWarning, StringComparison.Ordinal);
        Assert.False(Assert.Single(manager.Read().Extensions).Enabled);
        Assert.Equal(["echo"], stopped);
        await Assert.ThrowsAsync<IOException>(() => manager.SetEnabledAsync("echo", true, cancel));
        Assert.False(Assert.Single(manager.Read().Extensions).Enabled);
        recycleBlocked = false;
        await manager.SetEnabledAsync("echo", true, cancel);
        Assert.True(Assert.Single(manager.Read().Extensions).Enabled);

        feed.Latest = Release("1.1.0", BuildZip("1.1.0"));
        using (var declined = Assert.IsType<PendingExtension>(await manager.PrepareAsync(Source, false, "echo", cancel)))
        {
            Assert.Contains(declined.Tools, tool => tool.Name == "echo_write");
            Assert.Contains("edits-open-document", declined.Package.AcceptedEffects);
        }
        Assert.Equal("1.0.0", Assert.Single(manager.Read().Extensions).Version);
        using (var update = Assert.IsType<PendingExtension>(await manager.PrepareAsync(Source, false, "echo", cancel)))
        {
            recycleBlocked = true;
            await Assert.ThrowsAsync<IOException>(() => manager.ApplyAsync(update, cancel));
            Assert.Equal("1.0.0", Assert.Single(manager.Read().Extensions).Version);
            Assert.True(Directory.Exists(update.Tree));
            recycleBlocked = false;
            await manager.ApplyAsync(update, cancel);
        }
        Assert.Equal("1.1.0", Assert.Single(manager.Read().Extensions).Version);
        Assert.Equal("1.0.0", Assert.Single(manager.Read().Previous!).Version);

        recycleBlocked = true;
        await Assert.ThrowsAsync<IOException>(() => manager.RollbackAsync("echo", cancel));
        Assert.Equal("1.1.0", Assert.Single(manager.Read().Extensions).Version);
        recycleBlocked = false;
        await manager.RollbackAsync("echo", cancel);
        Assert.Equal("1.0.0", Assert.Single(manager.Read().Extensions).Version);

        feed.Latest = Release("1.2.0", BuildZip("1.2.0"));
        using (var update = Assert.IsType<PendingExtension>(await manager.PrepareAsync(Source, false, "echo", cancel)))
            await manager.ApplyAsync(update, cancel);
        var installedRoot = Path.Combine(root.Path, "extensions", "echo");
        Assert.False(Directory.Exists(Path.Combine(installedRoot, "1.1.0")));
        Assert.True(Directory.Exists(Path.Combine(installedRoot, "1.0.0")));
        Assert.True(Directory.Exists(Path.Combine(installedRoot, "1.2.0")));

        var staging = Path.Combine(root.Path, "extensions", ".staging");
        var abandoned = Directory.CreateDirectory(Path.Combine(staging, Guid.NewGuid().ToString("N"))).FullName;
        var unrelated = Directory.CreateDirectory(Path.Combine(staging, "unrelated")).FullName;
        var orphanedZip = Path.Combine(root.Path, "echo-1.1.0.swext.zip");
        File.WriteAllBytes(orphanedZip, BuildZip("1.1.0"));
        var orphaned = Path.Combine(installedRoot, "1.1.0");
        _ = ExtensionPackageVerifier.Verify(orphanedZip, orphaned, null, []);
        manager.CleanAbandonedPackages();
        Assert.False(Directory.Exists(abandoned));
        Assert.False(Directory.Exists(orphaned));
        Assert.True(Directory.Exists(unrelated));
        Assert.True(Directory.Exists(Path.Combine(installedRoot, "1.0.0")));
        Assert.True(Directory.Exists(Path.Combine(installedRoot, "1.2.0")));

        var data = Path.Combine(root.Path, "extension-data", "echo");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "keep.txt"), "fixture data");
        for (var fault = 0; fault < 3; fault++)
            ExtensionFaults.Record(root.Path, "echo", DateTimeOffset.UnixEpoch.AddSeconds(fault), solidWorks: false);
        Assert.NotNull(ExtensionFaults.Disabled(root.Path, "echo"));
        await manager.RemoveAsync("echo", false, cancel);
        Assert.Empty(manager.Read().Extensions);
        Assert.Empty(manager.Read().Previous!);
        Assert.False(Directory.Exists(Path.Combine(root.Path, "extensions", "echo")));
        Assert.Null(ExtensionFaults.Disabled(root.Path, "echo"));
        Assert.Equal("fixture data", File.ReadAllText(Path.Combine(data, "keep.txt")));
        Assert.Equal(["echo", "echo", "echo", "echo", "echo"], recycled);
        Assert.Equal(["echo", "echo", "echo", "echo", "echo"], stopped);
        Assert.Equal(8, changes);
        Assert.All(feed.Requests, request => Assert.Equal(200, request.Status));
    }

    [Fact]
    public async Task UpdateWaitsForIdleAndRechecksTheTreeBeforeCommit()
    {
        using var root = new FixtureFolder();
        await using var feed = FakeKnowledgeFeed.Start(Repository);
        using var http = new HttpClient(new LoopbackGitHub(feed.Url));
        var cancel = TestContext.Current.CancellationToken;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new Lease();
        var manager = new ExtensionManagement(root.Path, (_, _) => Task.CompletedTask, http)
        {
            WaitForFrontendIdle = (id, token) =>
            {
                Assert.Equal("echo", id);
                waiting.TrySetResult();
                return idle.Task.WaitAsync(token);
            },
        };
        feed.Latest = Release("1.0.0", BuildZip("1.0.0"));
        using (var offer = Assert.IsType<PendingExtension>(await manager.PrepareAsync(Source, false, null, cancel)))
            await manager.ApplyAsync(offer, cancel);
        feed.Latest = Release("1.1.0", BuildZip("1.1.0"));
        using var update = Assert.IsType<PendingExtension>(await manager.PrepareAsync(Source, false, "echo", cancel));
        var applying = manager.ApplyAsync(update, cancel);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3), cancel);
        Assert.Equal("1.0.0", Assert.Single(manager.Read().Extensions).Version);
        Assert.False(applying.IsCompleted);
        File.AppendAllText(Path.Combine(update.Tree, "frontend", "echo.exe"), "changed after review");
        idle.SetResult(lease);
        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => applying);
        Assert.Contains("does not match", refused.Message);
        Assert.True(lease.Disposed);
        Assert.Equal("1.0.0", Assert.Single(manager.Read().Extensions).Version);
    }

    [Fact]
    public async Task LocalOriginRemainsUnknownAndApiUpgradeDisablesIncompatibleRelease()
    {
        using var root = new FixtureFolder();
        var zip = Path.Combine(root.Path, "echo-1.0.0.swext.zip");
        File.WriteAllBytes(zip, BuildZip("1.0.0"));
        var cancel = TestContext.Current.CancellationToken;
        var manager = new ExtensionManagement(root.Path, (_, _) => Task.CompletedTask);
        using var offer = Assert.IsType<PendingExtension>(await manager.PrepareAsync(zip, true, null, cancel));
        Assert.Null(offer.Package.Source);
        await manager.ApplyAsync(offer, cancel);
        var compatible = new ExtensionManagement(root.Path, (_, _) => Task.CompletedTask, currentApi: 2);
        compatible.RecheckCompatibility();
        Assert.True(Assert.Single(compatible.Read().Extensions).Enabled);
        var incompatible = new ExtensionManagement(root.Path, (_, _) => Task.CompletedTask, currentApi: 3);
        incompatible.RecheckCompatibility();
        var installed = Assert.Single(incompatible.Read().Extensions);
        Assert.False(installed.Enabled);
        Assert.Contains("offers 2 through 3", installed.DisabledReason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => incompatible.SetEnabledAsync("echo", true, cancel));
        var data = Path.Combine(root.Path, "extension-data", "echo");
        Directory.CreateDirectory(data);
        await manager.RemoveAsync("echo", true, cancel);
        Assert.False(Directory.Exists(data));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisableAndRemoveHoldTheFrontendLeaseThroughProcessStop(bool remove)
    {
        using var root = new FixtureFolder();
        var zip = Path.Combine(root.Path, "echo-1.0.0.swext.zip");
        File.WriteAllBytes(zip, BuildZip("1.0.0"));
        var cancel = TestContext.Current.CancellationToken;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = new Lease();
        var stopped = false;
        var manager = new ExtensionManagement(root.Path, (_, _) => Task.CompletedTask)
        {
            AcquireFrontendMutation = (_, token) =>
            {
                waiting.TrySetResult();
                return idle.Task.WaitAsync(token);
            },
        };
        manager.StopFrontend = (_, _) =>
        {
            Assert.False(lease.Disposed);
            Assert.False(Assert.Single(manager.Read().Extensions).Enabled);
            stopped = true;
            return Task.CompletedTask;
        };
        using (var offer = Assert.IsType<PendingExtension>(await manager.PrepareAsync(zip, true, null, cancel)))
            await manager.ApplyAsync(offer, cancel);

        var pending = remove ? manager.RemoveAsync("echo", false, cancel) : manager.SetEnabledAsync("echo", false, cancel);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), cancel);
        Assert.True(Assert.Single(manager.Read().Extensions).Enabled);
        Assert.False(stopped);
        idle.SetResult(lease);
        await pending;
        Assert.True(stopped);
        Assert.True(lease.Disposed);
        if (remove)
            Assert.Empty(manager.Read().Extensions);
        else
            Assert.False(Assert.Single(manager.Read().Extensions).Enabled);
    }

    [Fact]
    public async Task ApiOneReleaseRunsOnApiTwoAndIsDisabledOnApiThree()
    {
        using var root = new FixtureFolder();
        using var binaries = new FixtureFolder();
        ExtensionRoutingTests.Install(binaries.Path, "service");
        await using var feed = FakeKnowledgeFeed.Start(Repository);
        using var http = new HttpClient(new LoopbackGitHub(feed.Url));
        var cancel = TestContext.Current.CancellationToken;
        var installer = new ExtensionManagement(root.Path, (_, _) => Task.CompletedTask, http);
        feed.Latest = Release("1.0.0", RoutableZip(binaries.Path, "1.0.0"));
        using (var initial = Assert.IsType<PendingExtension>(await installer.PrepareAsync(Source, false, null, cancel)))
            await installer.ApplyAsync(initial, cancel);

        var setup = new BridgeSetup
        {
            ExistingDataRoot = new(root.Path), InstallPackage = false, WorkerArgs = ["--fake-attached", "4242"],
        };
        await using (var bridge = await BridgeUnderTest.StartAsync(setup))
        {
            await using var client = await bridge.ConnectAsync();
            await Open(client);
            Assert.False((await client.CallAsync("echo_path", new { path = @"C:\work" })).IsError);
        }

        await using (var bridge = await BridgeUnderTest.StartAsync(setup with { CurrentExtensionApi = 2 }))
        {
            await using var first = await bridge.ConnectAsync();
            await using var second = await bridge.ConnectAsync();
            await Open(first);
            await Open(second);
            var supported = await SupportedApis(first);
            Assert.Equal([1, 2], supported);
            Assert.True(await HasEcho(first));
            Assert.True(await HasEcho(second));

            var job = await first.CallAsync("echo_service");
            Assert.False(job.IsError, job.Result.ToJsonString());
            var receipt = Assert.IsType<JsonObject>(job.Result["receipt"]);
            Assert.True(receipt["ok"]!.GetValue<bool>(), receipt.ToJsonString());
            var id = receipt["id"]!.GetValue<string>();
            var wait = Stopwatch.StartNew();
            var (outcome, isError) = await first.CallAsync("sw_change", new { id, waitSeconds = 5 });
            while (!isError && outcome["pending"] is not null && wait.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(25, cancel);
                (outcome, isError) = await first.CallAsync("sw_change", new { id, waitSeconds = 5 });
            }
            Assert.True(!isError && outcome["pending"] is null, outcome.ToJsonString() + "\n" + string.Join('\n', bridge.Log.Lines));
            Assert.True(outcome["ok"]?.GetValue<bool>(), outcome.ToJsonString());
            Assert.Equal("1.0.0", outcome["extension"]?["version"]?.GetValue<string>());
            Assert.Equal("revision", outcome["extension"]?["entry"]?.GetValue<string>());
            Assert.Contains(bridge.Log.Lines, line => line.StartsWith($"job.dispatched {id} ", StringComparison.Ordinal));
            var path = new { path = @"C:\work" };
            var before = await first.CallAsync("echo_path", path);
            Assert.False(before.IsError, before.Result.ToJsonString());

            feed.Latest = Release("1.1.0", RoutableZip(binaries.Path, "1.1.0"));
            var apiTwoInstaller = new ExtensionManagement(root.Path, (_, _) => Task.CompletedTask, http, currentApi: 2);
            using (var declined = Assert.IsType<PendingExtension>(await apiTwoInstaller.PrepareAsync(Source, false, "echo", cancel)))
                Assert.Equal("1.1.0", declined.Package.Version);
            Assert.Equal("1.0.0", Assert.Single(bridge.Host.ExtensionManagement.Read().Extensions).Version);
            Assert.True(await HasEcho(first));
            Assert.True(await HasEcho(second));
            var after = await second.CallAsync("echo_path", path);
            Assert.False(after.IsError, after.Result.ToJsonString());
            Assert.Equal(before.Result["pid"]!.GetValue<int>(), after.Result["pid"]!.GetValue<int>());

            await bridge.Host.ExtensionManagement.SetEnabledAsync("echo", false, cancel);
            Assert.False(await HasEcho(first));
            Assert.False(await HasEcho(second));
            await bridge.Host.ExtensionManagement.SetEnabledAsync("echo", true, cancel);
            await Open(first);
            await Open(second);
            using (var update = Assert.IsType<PendingExtension>(await apiTwoInstaller.PrepareAsync(Source, false, "echo", cancel)))
                await bridge.Host.ExtensionManagement.ApplyAsync(update, cancel);
            Assert.False(await HasEcho(first));
            Assert.False(await HasEcho(second));
            await Open(first);
            await Open(second);
            await bridge.Host.ExtensionManagement.RollbackAsync("echo", cancel);
            Assert.Equal("1.0.0", Assert.Single(bridge.Host.ExtensionManagement.Read().Extensions).Version);
            Assert.False(await HasEcho(first));
            Assert.False(await HasEcho(second));
        }

        await using (var bridge = await BridgeUnderTest.StartAsync(setup with { CurrentExtensionApi = 3 }))
        {
            await using var client = await bridge.ConnectAsync();
            var supported = await SupportedApis(client);
            Assert.Equal([2, 3], supported);
            Assert.False(await HasEcho(client));
            var installed = Assert.Single(bridge.Host.ExtensionManagement.Read().Extensions);
            Assert.False(installed.Enabled);
            Assert.Contains("offers 2 through 3", installed.DisabledReason);
            var refused = await bridge.Host.Router.OpenAsync("echo", cancel);
            Assert.NotNull(refused);
            Assert.Contains("offers 2 through 3", refused.ToJsonString(), StringComparison.Ordinal);

            var apiThreeInstaller = new ExtensionManagement(root.Path, (_, _) => Task.CompletedTask, http, currentApi: 3);
            var incompatible = await Assert.ThrowsAsync<InvalidDataException>(() => apiThreeInstaller.PrepareAsync(Source, false, "echo", cancel));
            Assert.Contains("offers 2 through 3", incompatible.Message, StringComparison.Ordinal);
        }

        async Task<bool> HasEcho(BridgeUnderTest.Client client) =>
            (await client.Mcp.ListToolsAsync(cancellationToken: cancel)).Any(tool => tool.Name == "echo_path");

        static async Task Open(BridgeUnderTest.Client client)
        {
            var opened = await client.CallAsync("extension_open", new { name = "echo" });
            Assert.False(opened.IsError, opened.Result.ToJsonString());
        }

        static async Task<int[]> SupportedApis(BridgeUnderTest.Client client)
        {
            var status = await client.CallAsync("sw_status", new { detail = "full" });
            Assert.False(status.IsError, status.Result.ToJsonString());
            return status.Result["extensionApis"]!.AsArray().Select(api => api!.GetValue<int>()).ToArray();
        }
    }

    internal static byte[] RoutableZip(string seed, string version)
    {
        var directory = Path.Combine(seed, "extensions", "echo", "1.0.0");
        var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(directory, file).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal);
        files.Remove("package.json");
        files["worker/Echo.dll"] = ManagedWorker("Revision");
        files["README.md"] = "Fixture release"u8.ToArray();
        files["LICENSE"] = "Test fixture license"u8.ToArray();
        var manifest = ExtensionJobs.ReadManifest(directory);
        files["extension.json"] = JsonSerializer.SerializeToUtf8Bytes(manifest with
        {
            Version = version,
            Publisher = manifest.Publisher with { Github = "test-owner" },
        }, JsonSerializerOptions.Web);
        return WriteZip(files);
    }

    internal static FeedRelease Release(string version, byte[] contents, string? fault = null) =>
        new("v" + version, "Extension fixture", [new FeedAsset(
            (fault == "prefix" ? "echo-other" : "echo") + $"-{version}.swext.zip", contents)
            { Digest = fault == "wrong digest" ? "sha256:" + new string('0', 64) : null }]);

    private static byte[] BuildZip(string version, string? fault = null)
    {
        var id = fault == "prefix" ? "echo-other" : "echo";
        var prefix = fault == "reserved prefix" ? "sw_" : "echo_";
        const string assembly = "worker/Echo.Worker.dll";
        var manifest = new JsonObject
        {
            ["schema"] = 1, ["id"] = id, ["name"] = "Echo", ["version"] = version,
            ["publisher"] = new JsonObject { ["name"] = "Test Publisher", ["github"] = fault == "wrong publisher" ? "other-owner" : "test-owner" },
            ["description"] = "Runs verification fixtures.",
            ["requires"] = new JsonObject { ["extensionApi"] = fault is "API" or "manifest faults" ? 99 : 1, ["swAgent"] = "*", ["kit"] = "*" },
            ["verifiedOn"] = new JsonArray("32.5.0", "34.1.1"),
            ["toolPrefix"] = prefix,
            ["worker"] = new JsonObject
            {
                ["assembly"] = assembly,
                ["entries"] = new JsonArray(new JsonObject
                {
                    ["name"] = "read", ["type"] = fault is "missing type" or "manifest faults" ? "Echo.Missing" : "Echo.Job",
                    ["effects"] = version == "1.0.0" ? new JsonArray("read-only") : new JsonArray("read-only", "edits-open-document"),
                }),
            },
            ["frontend"] = new JsonObject { ["service"] = id, ["startupSeconds"] = fault == "manifest faults" ? 0 : 5, ["command"] = new JsonArray("frontend/echo.exe") },
            ["tools"] = "tools.json",
        };

        var tools = new JsonArray(new JsonObject
        {
            ["name"] = prefix + (fault == "name" ? new string('x', 33 - prefix.Length) : "read"),
            ["description"] = fault is "description" or "manifest faults" ? new string('z', 2049) : "Returns the revision.",
            ["inputSchema"] = new JsonObject { ["type"] = "object" },
            ["annotations"] = new JsonObject { ["readOnlyHint"] = true },
            ["_meta"] = new JsonObject { ["sw-agent/effects"] = fault == "read-only mismatch" ? "edits-open-document" : "read-only" },
        });
        if (version != "1.0.0")
        {
            tools.Add(new JsonObject
            {
                ["name"] = "echo_write", ["description"] = "Writes to a model.",
                ["inputSchema"] = new JsonObject { ["type"] = "object" },
                ["annotations"] = new JsonObject { ["destructiveHint"] = true },
                ["_meta"] = new JsonObject { ["sw-agent/effects"] = "edits-open-document" },
            });
        }

        var managed = ManagedWorker();
        var zipFiles = new Dictionary<string, byte[]>
        {
            [assembly] = managed, ["frontend/echo.exe"] = [0], ["README.md"] = [0], ["LICENSE"] = [0],
            ["extension.json"] = System.Text.Encoding.UTF8.GetBytes(manifest.ToJsonString()),
            ["tools.json"] = System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["tools"] = tools }.ToJsonString()),
        };
        if (fault is "invalid string value" or "invalid property name")
        {
            var property = fault == "invalid string value" ? "Returns the revision." : "description";
            var json = System.Text.Encoding.UTF8.GetString(zipFiles["tools.json"]);
            zipFiles["tools.json"] = System.Text.Encoding.UTF8.GetBytes(json.Replace(property, @"\uD800", StringComparison.Ordinal));
        }
        if (fault == "native")
            zipFiles["worker/native.dll"] = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "kernel32.dll"));
        if (fault == "extra worker file")
            zipFiles["worker/notes.txt"] = [0];
        if (fault == "shared")
            zipFiles["worker/SwAgent.Kit.dll"] = managed;
        if (fault == "desktop framework")
            zipFiles["worker/PresentationFramework.dll"] = managed;
        if (fault == "extension.json directory")
        {
            zipFiles.Remove("extension.json");
            zipFiles["extension.json/child"] = [0];
        }
        return WriteZip(zipFiles, fault);
    }

    private static byte[] WriteZip(Dictionary<string, byte[]> zipFiles, string? fault = null)
    {
        var listed = new JsonArray([.. zipFiles.Select(item => (JsonNode)new JsonObject
        {
            ["path"] = item.Key, ["sha256"] = PackageVerifier.Sha256(item.Value),
        })]);
        if (fault == "package.json directory")
            zipFiles["package.json/child"] = [0];
        else
            zipFiles.Add("package.json", System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["files"] = listed }.ToJsonString()));
        if (fault == "unlisted")
            zipFiles["extra.txt"] = [0];
        if (fault == "traversal")
            zipFiles["frontend/../outside.txt"] = [0];

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in zipFiles)
            {
                using var content = zip.CreateEntry(file.Key).Open();
                content.Write(file.Value);
            }
        }
        return stream.ToArray();
    }

    // This fixture is read as metadata only. It intentionally has no executable method bodies.
    private static byte[] ManagedWorker(string entry = "Job")
    {
        var metadata = new MetadataBuilder();
        var version = new Version(1, 0, 0);
        metadata.AddModule(0, metadata.GetOrAddString("Echo.Worker.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Echo.Worker"), version, default, default, 0, AssemblyHashAlgorithm.None);
        var core = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"), version, default, default, 0, default);
        var api = metadata.AddAssemblyReference(metadata.GetOrAddString("SwAgent.Extensions"), version, default, default, 0, default);
        var obj = metadata.AddTypeReference(core, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));
        var contract = metadata.AddTypeReference(api, metadata.GetOrAddString("SwAgent.Extensions"), metadata.GetOrAddString("IExtensionJob"));
        var method = MetadataTokens.MethodDefinitionHandle(1);
        var field = MetadataTokens.FieldDefinitionHandle(1);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default, field, method);
        var job = metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString("Echo"), metadata.GetOrAddString(entry), obj, field, method);
        metadata.AddInterfaceImplementation(job, contract);
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            MethodImplAttributes.IL, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(new byte[] { 0x20, 0, 1 }),
            -1, MetadataTokens.ParameterHandle(1));
        var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder());
        var bytes = new BlobBuilder();
        pe.Serialize(bytes);
        return bytes.ToArray();
    }

    internal sealed class LoopbackGitHub(Uri origin) : DelegatingHandler(new HttpClientHandler { UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var prefix = uri.Host switch
            {
                "api.github.com" => "/repos/" + Repository,
                "github.com" => "/" + Repository,
                _ => throw new InvalidOperationException($"Unexpected request host {uri.Host}."),
            };
            Assert.StartsWith(prefix + "/releases/", uri.AbsolutePath);
            request.RequestUri = new Uri(origin, uri.AbsolutePath[prefix.Length..]);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class Lease : IDisposable
    {
        internal bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FixtureFolder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("swagent-x4-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
