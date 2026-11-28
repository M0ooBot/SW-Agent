using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Updates;
using Xunit;

namespace SwAgent.Bridge.Tests.Updates;

public sealed class AppUpdaterTests
{
    private static readonly AppRelease Offered = new(1, 2, 3, "1.2.0", "test.nupkg", 7, new string('0', 64),
        new Uri("https://example.com/tag/1.2.0"), new Uri("https://example.com/download/1.2.0/test.nupkg"));

    [Fact]
    public async Task Startup_and_repeat_checks_offer_metadata_without_using_a_previously_staged_package()
    {
        using var folder = new TempFolder();
        var staged = Path.Combine(folder.Path, "staged.nupkg");
        await File.WriteAllTextAsync(staged, "old package", TestContext.Current.CancellationToken);
        var feed = new FakeFeed();
        int notices = 0;
        using (var first = Create(feed, folder.Path))
        {
            first.Offered += _ => notices++;
            await first.CheckAsync();
            await first.CheckAsync();
            Assert.Equal(Offered, first.Status.Offer);
        }
        using var restarted = Create(feed, folder.Path);
        restarted.Offered += _ => notices++;
        await restarted.CheckAsync();
        Assert.Equal(Offered, restarted.Status.Offer);
        Assert.Equal(1, notices);
        Assert.Equal(0, feed.Downloads);
        Assert.True(File.Exists(staged));
    }

    [Theory]
    [InlineData(1, 2, 4)]
    [InlineData(2, 3, 4)]
    public async Task Replacement_of_any_offered_asset_needs_new_consent(long releaseId, long feedId, long assetId)
    {
        using var folder = new TempFolder();
        var feed = new FakeFeed();
        using var updates = Create(feed, folder.Path);
        await updates.CheckAsync();
        feed.Latest = Offered with { ReleaseId = releaseId, FeedId = feedId, AssetId = assetId };
        Assert.False(await updates.ApproveAsync(Offered));
        Assert.Equal(0, feed.Downloads);
        Assert.Equal(feed.Latest, updates.Status.Offer);
    }

    [Fact]
    public async Task Waiting_for_a_write_can_be_cancelled_and_fresh_consent_is_required()
    {
        using var folder = new TempFolder();
        var feed = new FakeFeed();
        var admission = new UpdateAdmission();
        using var write = admission.Enter();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var updates = new AppUpdater(feed, folder.Path, new MemoryLog(), TimeProvider.System,
            () => admission.TryClose() is { } lease ? (lease, null) : (null, "User change is awaiting confirmation."),
            (_, _) => Assert.Fail("Deferred update attempted to activate."), () => Assert.Fail("Deferred update quit the bridge."));
        updates.Changed += () =>
        {
            if (updates.Status.Phase == AppUpdatePhase.Waiting)
                waiting.TrySetResult();
        };
        await updates.CheckAsync();
        var attempt = updates.ApproveAsync(Offered);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, feed.Downloads);
        Assert.Contains("awaiting confirmation", updates.Status.Detail, StringComparison.Ordinal);
        updates.Cancel();
        Assert.False(await attempt);
        Assert.Equal(AppUpdatePhase.Idle, updates.Status.Phase);
        write!.Dispose();
        Assert.Empty(Directory.EnumerateFiles(folder.Path, "*.nupkg"));
    }

    [Fact]
    public async Task Final_admission_stays_closed_during_a_successful_handoff()
    {
        using var folder = new TempFolder();
        var feed = new FakeFeed();
        var admission = new UpdateAdmission();
        bool activated = false;
        bool quit = false;
        using var updates = new AppUpdater(feed, folder.Path, new MemoryLog(), TimeProvider.System,
            () => (admission.TryClose(), null), (release, path) =>
            {
                Assert.Equal(Offered, release);
                Assert.True(File.Exists(path));
                Assert.Null(admission.Enter());
                activated = true;
            }, () => quit = true);
        await updates.CheckAsync();
        Assert.True(await updates.ApproveAsync(Offered));
        Assert.True(activated);
        Assert.True(quit);
        Assert.Null(admission.Enter());
        Assert.Equal(1, feed.Downloads);
    }

    [Fact]
    public async Task A_bad_download_preserves_admission_and_cleans_up_its_staging_file()
    {
        using var folder = new TempFolder();
        var feed = new FakeFeed { BadDownload = true };
        using var updates = Create(feed, folder.Path);
        await updates.CheckAsync();
        Assert.False(await updates.ApproveAsync(Offered));
        Assert.Equal(AppUpdatePhase.Idle, updates.Status.Phase);
        Assert.Contains("Could not prepare", updates.Status.Detail, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(folder.Path, "*.nupkg"));
    }

    private static AppUpdater Create(FakeFeed feed, string directory) => new(feed, directory, new MemoryLog(),
        TimeProvider.System, () => throw new InvalidOperationException("Unexpected admission"),
        (_, _) => Assert.Fail("Unapproved update attempted to activate."), () => Assert.Fail("Unapproved update quit the bridge."));

    private sealed class FakeFeed : IAppReleaseFeed
    {
        public AppRelease? Latest { get; set; } = Offered;
        public bool BadDownload { get; init; }
        public int Downloads { get; private set; }

        public Task<AppRelease?> CheckAsync(CancellationToken cancel) => Task.FromResult(Latest);

        public async Task DownloadAsync(AppRelease release, string path, CancellationToken cancel)
        {
            Downloads++;
            await File.WriteAllTextAsync(path, "package", cancel);
            if (BadDownload)
                throw new InvalidDataException("Hash mismatch");
        }
    }
}
