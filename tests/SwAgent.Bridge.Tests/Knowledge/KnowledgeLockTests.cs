using System.Diagnostics;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core;
using SwAgent.Tests.Shared;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>The knowledge lock (SPEC/03 §13.1): a file held with no sharing; a second holder waits, a CLI mode at most 5 minutes.</summary>
public sealed class KnowledgeLockTests : IDisposable
{
    private readonly TempFolder _temp = new();

    private string LockPath => Path.Combine(_temp.Path, "knowledge.lock");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task A_second_holder_waits_until_the_first_lets_go()
    {
        var first = KnowledgeLock.TryAcquire(LockPath);
        Assert.NotNull(first);
        Assert.Null(KnowledgeLock.TryAcquire(LockPath));

        var second = KnowledgeLock.AcquireAsync(LockPath, null, TestContext.Current.CancellationToken);
        await Task.Delay(1200, TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);
        first!.Dispose();

        using var taken = await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Null(KnowledgeLock.TryAcquire(LockPath));
    }

    [Fact]
    public async Task A_wait_with_a_limit_gives_up_saying_so()
    {
        using var held = KnowledgeLock.TryAcquire(LockPath);
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => KnowledgeLock.AcquireAsync(LockPath, TimeSpan.FromMilliseconds(600), TestContext.Current.CancellationToken));
        Assert.Equal("SW-Agent is installing knowledge; try again.", ex.Message);
    }

    [Fact]
    public async Task An_install_waits_for_the_holder_of_the_lock()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        var zip = Path.Combine(_temp.Path, "p.zip");
        KnowledgeRig.Release("2.1.0").WriteZip(zip);
        var held = KnowledgeLock.TryAcquire(rig.Root.KnowledgeLockPath)!;

        var install = rig.Updater.InstallZipAsync(zip, TestContext.Current.CancellationToken);
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.False(install.IsCompleted);
        held.Dispose();

        Assert.Equal(KnowledgeOutcomeKind.Installed, (await install.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Kind);
    }

    [Fact]
    public async Task A_running_bridge_reloads_two_cli_installs_and_owns_cleanup()
    {
#if !DEBUG
        Assert.Skip("--install-knowledge-zip and --instance are Debug-only switches; this runs against a Debug build.");
#endif
        var instance = SwAgent.Bridge.Tests.Support.FakeWorkers.NewInstance();
        var root = DataRoot.ForCurrentUser(instance);
        var bridgePath = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var old = TestPackageBuilder.Standard("2.0.0").WriteFolder(root.SkillsVersionDir("2.0.0"));
            new CurrentState("2.0.0", null, []).Write(root.CurrentJsonPath);
            using var service = new KnowledgeService(root, null);
            var options = new KnowledgeUpdaterOptions(KnowledgePin.Compiled, SemanticVersion.Parse("0.1.0"), "test");
            await using var bridge = new KnowledgeUpdater(root, options, service, new SwAgent.Bridge.Tests.Support.MemoryLog(), TimeProvider.System);
            bridge.Start();
            await SwAgent.Bridge.Tests.Support.FakeWorkers.Until(() => service.PackageVersion == "2.0.0", TimeSpan.FromSeconds(20), "the running bridge to load knowledge");

            foreach (var version in new[] { "2.1.0", "2.2.0" })
            {
                var zip = Path.Combine(_temp.Path, version + ".zip");
                TestPackageBuilder.Standard(version).WriteZip(zip);
                using var process = Process.Start(new ProcessStartInfo(bridgePath)
                {
                    ArgumentList = { "--install-knowledge-zip", zip, "--instance", instance },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                })!;
                var output = process.StandardOutput.ReadToEndAsync(ct);
                var error = process.StandardError.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(60), ct);
                Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}: {await output} {await error}");
                Assert.True(service.DbEntry("reading-01-read-the-title", "full", SwAgent.Core.Paths.CallerInfo.Windows).Ok);
            }

            await SwAgent.Bridge.Tests.Support.FakeWorkers.Until(() => service.PackageVersion == "2.2.0" && !Directory.Exists(old),
                TimeSpan.FromSeconds(20), "watcher reload and bridge cleanup");
            Assert.True(Directory.Exists(root.SkillsVersionDir("2.1.0")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root.Root))
                Directory.Delete(root.Root, recursive: true);
        }
    }

    /// <summary>
    /// Between two processes (SPEC/03 §18.1): the bridge's CLI mode <c>--install-knowledge-zip</c> for a test instance
    /// waits while this process holds that instance's lock, then installs. The test instance's data root is deleted after.
    /// </summary>
    [Fact]
    public async Task The_cli_mode_in_another_process_waits_for_the_lock()
    {
#if !DEBUG
        Assert.Skip("--install-knowledge-zip and --instance are Debug-only switches; this runs against a Debug build.");
#endif
        var bridge = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        Assert.True(File.Exists(bridge), bridge);
        var instance = SwAgent.Bridge.Tests.Support.FakeWorkers.NewInstance();
        var root = DataRoot.ForCurrentUser(instance);
        try
        {
            var zip = Path.Combine(_temp.Path, "p.zip");
            TestPackageBuilder.Standard("2.0.0").WriteZip(zip);
            var held = KnowledgeLock.TryAcquire(root.KnowledgeLockPath)!;
            using var process = Process.Start(new ProcessStartInfo(bridge)
            {
                ArgumentList = { "--install-knowledge-zip", zip, "--instance", instance },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);

            await Task.Delay(2000, TestContext.Current.CancellationToken);
            Assert.False(process.HasExited, "the CLI mode did not wait for the lock");
            Assert.False(Directory.Exists(root.SkillsVersionDir("2.0.0")));
            held.Dispose();

            await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}: {await output} {await error}");
            Assert.Equal("2.0.0", CurrentState.Read(root.CurrentJsonPath)!.Current);
            Assert.True(File.Exists(Path.Combine(root.SkillsVersionDir("2.0.0"), "package.json")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root.Root))
                Directory.Delete(root.Root, recursive: true);
        }
    }
}
