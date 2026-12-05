#if DEBUG
using System.Text.Json;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Tests.Shared;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>
/// The knowledge Debug pipe commands (SPEC/03 §17) on a whole bridge whose updater reads the fake feed: each calls the
/// updater's action and answers when it has ended; <c>sw_status</c> and <c>status.json</c> follow.
/// </summary>
public sealed class KnowledgeCommandsTests
{
    [Fact]
    public async Task Check_review_later_install_and_rollback_through_the_pipe()
    {
        await using var feed = FakeKnowledgeFeed.Start();
        var pinned = TestPackageBuilder.Standard("2.0.0").ZipBytes();
        var pin = KnowledgePin.Parse("v2.0.0 sha256:" + TestPackageBuilder.Sha256(pinned));
        feed.AddDownload(pin.Tag, new FeedAsset(pin.AssetName, pinned));
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            TestCommands = true,
            InstallPackage = false,
            KnowledgeUpdates = new KnowledgeUpdaterOptions(pin, SemanticVersion.Parse("0.1.0"), "0.1.0-test")
            {
                Source = KnowledgeSource.Feed(feed.Url, pin),
                StartDelay = TimeSpan.FromHours(1), // no scheduled check during the test
            },
        });
        // The lookup package switches before the updater publishes the status read by the pipe.
        var updater = bridge.Host.Knowledge;
        var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ObserveInstall()
        {
            if (updater.Status is { Current: "2.0.0", Installing: null })
                installed.TrySetResult();
        }

        updater.Changed += ObserveInstall;
        try
        {
            ObserveInstall();
            await installed.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
        finally
        {
            updater.Changed -= ObserveInstall;
        }
        Assert.Equal("Knowledge 2.0.0", Message(await bridge.CommandAsync("knowledge-status")));

        feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0", changeScript: true));
        Assert.StartsWith("pending: 2.1.0 waits for review", Message(await bridge.CommandAsync("knowledge-check")), StringComparison.Ordinal);
        Assert.Equal("Knowledge 2.0.0, update 2.1.0 waiting for review", Message(await bridge.CommandAsync("knowledge-status")));
        await using (var client = await bridge.ConnectAsync())
        {
            var (status, _) = await client.CallAsync("sw_status", new { detail = "full" });
            Assert.Contains("Knowledge update 2.1.0 waiting for review", status["summary"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal("2.0.0", status["versions"]!["package"]!.GetValue<string>());
            Assert.Equal("2.1.0", status["knowledge"]!["pending"]!.GetValue<string>());
        }
        await FakeWorkers.Until(() => (string?)StatusJsonFile.Read(bridge.DataRoot.StatusJsonPath)?["knowledge"]?["pending"] == "2.1.0", TimeSpan.FromSeconds(10), "status.json to show the pending update");

        Assert.Equal("Knowledge 2.0.0, update 2.1.0 waiting for review", Message(await bridge.CommandAsync("knowledge-later")));
        Assert.Equal("the pending update changed; open the review again", Error(await bridge.CommandAsync("knowledge-install-pending 2.1.0 " + new string('0', 64))));
        Assert.StartsWith("knowledge-install-pending takes", Error(await bridge.CommandAsync("knowledge-install-pending 2.1.0")), StringComparison.Ordinal);
        var sha = PendingRelease.Read(bridge.DataRoot.PendingReleasePath("2.1.0")).PackageSha256;
        Assert.Equal("Knowledge 2.1.0", Message(await bridge.CommandAsync($"knowledge-install-pending 2.1.0 {sha}")));
        await using (var client = await bridge.ConnectAsync())
        {
            var (status, _) = await client.CallAsync("sw_status");
            Assert.Equal("2.1.0", status["versions"]!["package"]!.GetValue<string>());
        }
        await FakeWorkers.Until(() => (string?)StatusJsonFile.Read(bridge.DataRoot.StatusJsonPath)?["knowledge"]?["version"] == "2.1.0", TimeSpan.FromSeconds(10), "status.json to show the new version");

        Assert.Equal("Knowledge 2.0.0", Message(await bridge.CommandAsync("knowledge-rollback")));
        Assert.Equal("2.0.0", bridge.Knowledge.PackageVersion);
        Assert.Equal("Knowledge 2.1.0", Message(await bridge.CommandAsync("knowledge-rollback"))); // rolling back again swaps back
    }

    [Fact]
    public async Task A_bridge_without_a_source_answers_the_check_and_lookups_say_why()
    {
        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup { TestCommands = true, InstallPackage = false });

        Assert.StartsWith("nosource: ", Message(await bridge.CommandAsync("knowledge-check")), StringComparison.Ordinal);
        Assert.Equal("Knowledge: none installed", Message(await bridge.CommandAsync("knowledge-status")));
        await using var client = await bridge.ConnectAsync();
        var (result, isError) = await client.CallAsync("db_search", new { query = "title" });
        Assert.True(isError);
        Assert.Equal("No knowledge package is installed. Install SW-Agent's knowledge with tools\\dev-install.ps1.", result["error"]!["message"]!.GetValue<string>());
    }

    private static string Message(JsonElement answer)
    {
        Assert.True(answer.GetProperty("ok").GetBoolean(), answer.ToString());
        return answer.GetProperty("message").GetString()!;
    }

    private static string Error(JsonElement answer)
    {
        Assert.False(answer.GetProperty("ok").GetBoolean(), answer.ToString());
        return answer.GetProperty("error").GetString()!;
    }
}
#endif
