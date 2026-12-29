using System.Globalization;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;
using SwAgent.Tests.Shared;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>
/// Checking, installing, review, rollback and refusals through the fake feed (SPEC/03 §13.2–§13.6, §18.1): what is
/// installed, what current.json and knowledge-update.json say, what lookups answer, what the feed was asked.
/// </summary>
public sealed class KnowledgeUpdaterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_pinned_package_installs_on_an_empty_data_root_and_a_second_run_does_nothing()
    {
        await using var rig = await KnowledgeRig.StartAsync();

        Assert.Equal(new CurrentState("2.0.0", null, []).ToString(), rig.Current!.ToString());
        Assert.Equal("2.0.0", rig.Service.PackageVersion);
        Assert.True(rig.Service.DbSearch("title").Ok);
        Assert.Equal(["2.0.0"], rig.Folders().Skills);
        Assert.Empty(rig.Folders().Staging);
        Assert.Contains(rig.Notices, n => n.Kind == KnowledgeNoticeKind.Installed && n.Version == "2.0.0");

        var again = await rig.Updater.InstallPinnedAsync(Ct);

        Assert.Equal(KnowledgeOutcomeKind.NothingToDo, again.Kind);
        Assert.Equal(["/releases/download/v2.0.0/sw-macro-database-2.0.0.zip"], rig.Feed.Requests.Select(r => r.Path));
    }

    [Fact]
    public async Task The_bundled_pin_installs_offline_and_preserves_a_newer_compatible_package()
    {
        var pinned = KnowledgeRig.Release("2.0.0");
        await using var rig = await KnowledgeRig.StartAsync(installPinned: false, pinned: pinned);
        using var bundle = new TempFolder();
        var path = Path.Combine(bundle.Path, "knowledge.zip");
        await File.WriteAllBytesAsync(path, pinned.ZipBytes(), Ct);
        KnowledgeUpdaterOptions Offline(KnowledgeUpdaterOptions options) => options with
        {
            BundledPinnedPath = path,
            Http = () => throw new InvalidOperationException("Bundled knowledge must install without HTTP."),
        };
        rig.NewUpdater(Offline);
        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.Updater.InstallPinnedAsync(Ct)).Kind);
        Assert.Equal("2.0.0", rig.Current!.Current);

        rig.NewUpdater();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.CheckAsync()).Kind);
        rig.NewUpdater(Offline, newProcess: true);
        Assert.Equal(KnowledgeOutcomeKind.NothingToDo, (await rig.Updater.InstallPinnedAsync(Ct)).Kind);
        Assert.Equal("2.1.0", rig.Current!.Current);
    }

    [Fact]
    public async Task A_newer_release_with_the_same_scripts_installs_at_once()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Installed, outcome.Kind);
        Assert.Equal(new CurrentState("2.1.0", "2.0.0", []).ToString(), rig.Current!.ToString());
        Assert.Equal("2.1.0", rig.Service.PackageVersion);
        Assert.Equal(["2.0.0", "2.1.0"], rig.Folders().Skills);
        Assert.Empty(rig.Folders().Pending);
        Assert.Empty(rig.Folders().Staging);
        Assert.Equal(2, rig.Folders().Index.Length); // current's and previous's
        Assert.Contains(rig.Notices, n => n.Kind == KnowledgeNoticeKind.Installed && n.Text == "Knowledge updated to 2.1.0.");
        Assert.Equal(rig.Feed.LatestETag(), rig.Cache.ETag);
        Assert.Null(rig.Cache.RetryAfter);
        var latest = rig.Feed.Requests.Single(r => r.Path == "/releases/latest");
        Assert.Equal(("SW-Agent/" + KnowledgeRig.BridgeVersion, "application/vnd.github+json"), (latest.UserAgent, latest.Accept));
        Assert.Equal("Knowledge 2.1.0", rig.Updater.StatusLine);
        Assert.Equal("2.0.0", rig.Updater.Status.RollbackTo);
    }

    [Fact]
    public async Task A_release_that_changes_a_script_waits_for_review_and_installs_only_as_reviewed()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0", changeScript: true), "## 2.1.0\n\n- convert-step changed\n");

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Pending, outcome.Kind);
        Assert.Contains("convert-step changed", outcome.Text, StringComparison.Ordinal);
        Assert.Equal("2.0.0", rig.Service.PackageVersion);
        Assert.Equal(["2.1.0", "2.1.0.release.json"], rig.Folders().Pending);
        Assert.Equal("Knowledge 2.0.0, update 2.1.0 waiting for review", rig.Updater.StatusLine);
        Assert.Contains(rig.Notices, n => n.Kind == KnowledgeNoticeKind.WaitingForReview && n.Version == "2.1.0");
        var release = PendingRelease.Read(rig.Root.PendingReleasePath("2.1.0"));
        Assert.Equal(("v2.1.0", "## 2.1.0\n\n- convert-step changed\n", "sw-macro-database-2.1.0.zip"), (release.Release.Tag, release.Release.Notes, release.Asset.Name));
        Assert.Equal(rig.Feed.LatestETag(), rig.Cache.ETag);

        Assert.Equal("the pending update changed; open the review again", await rig.Updater.InstallPendingAsync("2.1.0", new string('0', 64), Ct));
        Assert.Equal("the pending update changed; open the review again", await rig.Updater.InstallPendingAsync("2.2.0", release.PackageSha256, Ct));
        Assert.Equal("Knowledge 2.0.0, update 2.1.0 waiting for review", rig.Updater.Later());
        Assert.Equal("2.1.0", rig.Updater.Status.Pending);

        Assert.Null(await rig.Updater.InstallPendingAsync("2.1.0", release.PackageSha256, Ct));

        Assert.Equal(new CurrentState("2.1.0", "2.0.0", []).ToString(), rig.Current!.ToString());
        Assert.Equal("2.1.0", rig.Service.PackageVersion);
        Assert.Empty(rig.Folders().Pending);
        Assert.Equal("Knowledge 2.1.0", rig.Updater.StatusLine);
    }

    [Fact]
    public async Task A_pending_package_changed_on_disk_is_not_installed_and_is_deleted()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0", changeScript: true));
        await rig.CheckAsync();
        var sha = PendingRelease.Read(rig.Root.PendingReleasePath("2.1.0")).PackageSha256;
        File.AppendAllText(Path.Combine(rig.Root.PendingVersionDir("2.1.0"), "scripts", "convert-step", "script.csx"), "// tampered\n");

        Assert.Equal("the pending update changed; open the review again", await rig.Updater.InstallPendingAsync("2.1.0", sha, Ct));
        Assert.Equal("2.0.0", rig.Service.PackageVersion);
        Assert.Empty(rig.Folders().Pending);
        Assert.Equal(KnowledgeOutcomeKind.Pending, (await rig.CheckAsync()).Kind);
        Assert.Contains(rig.Feed.Requests, r => r.Path == "/releases/latest" && r.Status == 304);
    }

    [Fact]
    public async Task A_newer_release_replaces_the_pending_one_and_one_at_or_below_it_is_not_offered()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0", changeScript: true));
        await rig.CheckAsync();

        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0", changeScript: true), "other notes, another ETag");
        Assert.Contains("not newer than 2.1.0, which waits for review", (await rig.CheckAsync()).Text, StringComparison.Ordinal);

        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.2.0", changeScript: true));
        Assert.Equal(KnowledgeOutcomeKind.Pending, (await rig.CheckAsync()).Kind);
        Assert.Equal(["2.2.0", "2.2.0.release.json"], rig.Folders().Pending);
    }

    [Fact]
    public async Task Rollback_swaps_and_the_version_rolled_back_from_is_not_offered_until_a_newer_one_appears()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        await rig.CheckAsync();

        Assert.Null(await rig.Updater.RollbackAsync(Ct));

        Assert.Equal(new CurrentState("2.0.0", "2.1.0", ["2.1.0"]).ToString(), rig.Current!.ToString());
        Assert.Equal("2.0.0", rig.Service.PackageVersion);
        Assert.Equal("2.1.0", rig.Updater.Status.RollbackTo); // rolling back again is offered: it swaps back

        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"), "republished notes");
        var again = await rig.CheckAsync();
        Assert.Contains("skipped", again.Text, StringComparison.Ordinal);
        Assert.Equal("2.0.0", rig.Service.PackageVersion);

        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.2.0"));
        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.CheckAsync()).Kind);
        Assert.Equal(new CurrentState("2.2.0", "2.0.0", ["2.1.0"]).ToString(), rig.Current!.ToString());
        Assert.Equal(["2.0.0", "2.2.0"], rig.Folders().Skills);
    }

    [Fact]
    public async Task Rolling_back_again_swaps_back_and_takes_the_version_out_of_skipped()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        await rig.CheckAsync();
        Assert.Null(await rig.Updater.RollbackAsync(Ct));

        Assert.Null(await rig.Updater.RollbackAsync(Ct));

        Assert.Equal(new CurrentState("2.1.0", "2.0.0", []).ToString(), rig.Current!.ToString());
        Assert.Equal("2.1.0", rig.Service.PackageVersion);
    }

    [Fact]
    public async Task Rollback_is_not_offered_below_the_pin()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        await rig.CheckAsync();
        Assert.Equal("2.0.0", rig.Updater.Status.RollbackTo);

        // A bridge pinned to 2.1.0 (an update of SW-Agent): 2.0.0 is below its floor.
        var pin = KnowledgePin.Parse("v2.1.0 sha256:" + new string('a', 64));
        rig.NewUpdater(o => o with { Pin = pin });
        await rig.Updater.InstallPinnedAsync(Ct); // nothing to do: 2.1.0 is current

        Assert.Null(rig.Updater.Status.RollbackTo);
        Assert.Contains("no installed package to roll back to", await rig.Updater.RollbackAsync(Ct), StringComparison.Ordinal);
        Assert.Equal("2.1.0", rig.Service.PackageVersion);
    }

    [Theory]
    [InlineData(nameof(PackageFault.UnlistedFile), "'skills/sw-macro-database/unlisted.md' is in the package but not in package.json's files")]
    [InlineData(nameof(PackageFault.MissingFile), "'skills/sw-macro-contribute/SKILL.md' is listed in package.json but not in the package")]
    [InlineData(nameof(PackageFault.BadHash), "'skills/sw-macro-database/SKILL.md' does not have the SHA-256 package.json lists")]
    [InlineData(nameof(PackageFault.PathRuleName), "the zip entry 'skills/sw-macro-database/entries/bad name.md' breaks the path rule")]
    [InlineData(nameof(PackageFault.DuplicateNameInTwoCases), "two entries named 'SKILLS/sw-macro-database/SKILL.md' (ignoring case)")]
    [InlineData(nameof(PackageFault.ConflictingDirectoryCase), "names the folder 'skills' as 'SKILLS' too")]
    [InlineData(nameof(PackageFault.FileAndDirectoryClash), "the zip entry 'skills' is a file and a folder")]
    [InlineData(nameof(PackageFault.ListedPathCaseMismatch), "'skills/sw-macro-database/skill.md' is in the package but not in package.json's files")]
    [InlineData(nameof(PackageFault.BackupSkillOnly), "the package has no skills/sw-macro-contribute/ (its SKILL.md is missing)")]
    [InlineData(nameof(PackageFault.SymlinkEntry), "'skills/sw-macro-database/link' is a symbolic link")]
    [InlineData(nameof(PackageFault.OversizedEntry), "the zip extracts to more than 1 MiB")]
    [InlineData(nameof(PackageFault.TooNewMinKit), "needs SW-Agent with Kit 99.0.0 or later")]
    [InlineData(nameof(PackageFault.NoContributeSkill), "the package has no skills/sw-macro-contribute/ (its SKILL.md is missing)")]
    [InlineData(nameof(PackageFault.NoDatabaseSkill), "the package has no skills/sw-macro-database/ (its SKILL.md is missing)")]
    [InlineData(nameof(PackageFault.ScriptMetadataDisagrees), "script 'convert-step' says irreversible true, its script.json false")]
    public async Task A_faulty_release_is_refused_with_nothing_installed_and_not_offered_again(string faultName, string reason)
    {
        var fault = Enum.Parse<PackageFault>(faultName);
        await using var rig = await KnowledgeRig.StartAsync(shape: o => o with { Limits = VerifierLimits.Default with { MaxExtractedBytes = 1 << 20 } });
        var release = KnowledgeRig.Release("2.1.0");
        release.Fault = fault;
        release.OversizedBytes = (1 << 20) + 1;
        rig.Feed.Latest = FeedRelease.Of(release);

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Refused, outcome.Kind);
        Assert.Contains(reason, outcome.Text, StringComparison.Ordinal);
        AssertNothingInstalled(rig);
        Assert.Equal(("2.1.0", KnowledgeRig.BridgeVersion), (rig.Cache.Refused?.Version, rig.Cache.Refused?.BridgeVersion));
        Assert.Equal(rig.Feed.LatestETag(), rig.Cache.ETag); // an end state
        Assert.Null(rig.Cache.RetryAfter);
        Assert.Contains(rig.Notices, n => n.Kind == KnowledgeNoticeKind.Refused && n.Version == "2.1.0");

        rig.Feed.Latest = rig.Feed.Latest with { Notes = "same release, another ETag" };
        Assert.Contains("refused before by this SW-Agent", (await rig.CheckAsync()).Text, StringComparison.Ordinal);
        Assert.Equal(1, rig.Feed.Requests.Count(r => r.Path.StartsWith("/releases/download/v2.1.0/", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_wrong_digest_is_refused_after_a_complete_download()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        var release = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        rig.Feed.Latest = release with { Assets = [release.Assets[0] with { Digest = "sha256:" + new string('b', 64) }] };

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Refused, outcome.Kind);
        Assert.Contains("not the release's digest", outcome.Text, StringComparison.Ordinal);
        AssertNothingInstalled(rig);
    }

    [Fact]
    public async Task A_too_new_minKit_is_offered_again_under_a_bridge_with_a_higher_kit()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        var release = KnowledgeRig.Release("2.1.0");
        release.MinKit = "0.2.0";
        rig.Feed.Latest = FeedRelease.Of(release);
        Assert.Equal(KnowledgeOutcomeKind.Refused, (await rig.CheckAsync()).Kind);

        rig.NewUpdater(o => o with { Kit = SemanticVersion.Parse("0.2.0"), RefusalKey = KnowledgeRig.BridgeVersion + " (Kit 0.2.0)" });

        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.CheckAsync()).Kind);
        Assert.Equal("2.1.0", rig.Service.PackageVersion);
        Assert.Contains(rig.Feed.Requests, r => r.Path == "/releases/latest" && r.Status == 304);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_short_download_is_transient_not_refused_and_is_retried(bool cutConnection)
    {
        await using var rig = await KnowledgeRig.StartAsync();
        var release = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        rig.Feed.Latest = release with { Assets = [release.Assets[0] with { ServeBytes = release.Assets[0].Bytes.Length / 2, CutConnection = cutConnection }] };

        var before = DateTimeOffset.UtcNow;
        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Failed, outcome.Kind);
        if (!cutConnection)
            Assert.Contains("the download ended after", outcome.Text, StringComparison.Ordinal);
        AssertTransient(rig, before);

        rig.Feed.Latest = release;
        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.CheckAsync()).Kind);
        Assert.Null(rig.Cache.RetryAfter);
    }

    [Fact]
    public async Task An_asset_not_uploaded_is_transient()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        var release = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        rig.Feed.Latest = release with { Assets = [release.Assets[0] with { State = "starter" }] };

        var before = DateTimeOffset.UtcNow;
        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Failed, outcome.Kind);
        Assert.Contains("is not uploaded yet (state 'starter')", outcome.Text, StringComparison.Ordinal);
        AssertTransient(rig, before);
        Assert.DoesNotContain(rig.Feed.Requests, r => r.Path.StartsWith("/releases/download/v2.1.0/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_500_is_silent_logged_and_retried_after_an_hour()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.0.0"));
        await rig.CheckAsync(); // not offered: an end state, the ETag stored
        var etag = rig.Cache.ETag;
        Assert.NotNull(etag);
        rig.Feed.FailWith500 = true;
        var before = DateTimeOffset.UtcNow;

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Failed, outcome.Kind);
        Assert.Contains("HTTP 500", outcome.Text, StringComparison.Ordinal);
        AssertTransient(rig, before);
        Assert.Equal(etag, rig.Cache.ETag); // not stored, not dropped
        Assert.True(rig.Log.Has("knowledge.checkFailed"));
        Assert.DoesNotContain(rig.Notices, n => n.Kind == KnowledgeNoticeKind.Refused);
    }

    [Fact]
    public async Task The_stored_etag_is_sent_and_a_304_is_nothing_new()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("1.9.0")); // older than current: not offered, an end state
        Assert.Contains("not newer than the installed 2.0.0", (await rig.CheckAsync()).Text, StringComparison.Ordinal);

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.UpToDate, outcome.Kind);
        var latest = rig.Feed.Requests.Where(r => r.Path == "/releases/latest").ToList();
        Assert.Equal([(null, 200), (rig.Feed.LatestETag(), 304)], latest.Select(r => (r.IfNoneMatch, r.Status)));
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("v2")]
    [InlineData("2.1.0")]
    public async Task A_tag_that_is_not_a_version_is_ignored_not_refused(string tag)
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0")) with { Tag = tag };

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.UpToDate, outcome.Kind);
        Assert.Contains("is not a version; ignored", outcome.Text, StringComparison.Ordinal);
        Assert.Null(rig.Cache.Refused);
        Assert.True(rig.Log.Has("knowledge.tagIgnored"));
    }

    [Fact]
    public async Task With_no_current_package_a_check_installs_the_pinned_one()
    {
        await using var rig = await KnowledgeRig.StartAsync(installPinned: false);
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Installed, outcome.Kind);
        Assert.Contains("pinned", outcome.Text, StringComparison.Ordinal);
        Assert.Equal("2.0.0", rig.Service.PackageVersion);
        Assert.DoesNotContain(rig.Feed.Requests, r => r.Path == "/releases/latest");
    }

    [Fact]
    public async Task A_pinned_install_that_fails_says_why_in_lookups_and_sets_retry_after()
    {
        await using var rig = await KnowledgeRig.StartAsync(installPinned: false);
        rig.Feed.FailWith500 = true;
        var before = DateTimeOffset.UtcNow;

        var outcome = await rig.Updater.InstallPinnedAsync(Ct);

        Assert.Equal(KnowledgeOutcomeKind.Failed, outcome.Kind);
        Assert.True(rig.Cache.RetryAfter >= before.AddMinutes(59));
        var message = (string?)KnowledgeToolsTests.Error(rig.Service.DbSearch("title"), ErrorCode.NotFound)["message"];
        Assert.StartsWith("The knowledge package could not be installed: ", message, StringComparison.Ordinal);
        Assert.EndsWith("Check the network, or run tools\\dev-install.ps1.", message, StringComparison.Ordinal);

        rig.Feed.FailWith500 = false;
        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.Updater.InstallPinnedAsync(Ct)).Kind);
        Assert.True(rig.Service.DbSearch("title").Ok);
    }

    [Fact]
    public async Task A_pinned_download_whose_digest_is_not_the_pins_is_not_installed()
    {
        await using var rig = await KnowledgeRig.StartAsync(installPinned: false);
        rig.Feed.AddDownload(rig.Pin.Tag, new FeedAsset(rig.Pin.AssetName, KnowledgeRig.Release("2.0.0", changeScript: true).ZipBytes()));

        var outcome = await rig.Updater.InstallPinnedAsync(Ct);

        Assert.Equal(KnowledgeOutcomeKind.Failed, outcome.Kind);
        Assert.Contains("not the pin's", outcome.Text, StringComparison.Ordinal);
        Assert.Null(rig.Current);
        Assert.Empty(rig.Folders().Skills);
        Assert.Empty(rig.Folders().Staging);
    }

    [Fact]
    public async Task A_bridge_without_a_source_makes_no_request()
    {
        using var temp = new TempFolder();
        var root = new DataRoot(Path.Combine(temp.Path, "data"), "e2e");
        using var service = new KnowledgeService(root, null);
        var log = new SwAgent.Bridge.Tests.Support.MemoryLog();
        var asked = 0;
        var options = new KnowledgeUpdaterOptions(KnowledgePin.Compiled, BuiltKit.Version, "0.1.0-test")
        {
            Source = KnowledgeSource.For(root.Instance, null, null),
            Http = () =>
            {
                Interlocked.Increment(ref asked);
                throw new InvalidOperationException("no HTTP from a test instance without the feed");
            },
            StartDelay = TimeSpan.Zero,
        };
        await using var updater = new KnowledgeUpdater(root, options, service, log, TimeProvider.System);
        updater.Start();
        await SwAgent.Bridge.Tests.Support.FakeWorkers.Until(() => service.Problem != KnowledgeService.LoadingProblem, TimeSpan.FromSeconds(10), "the first operation");

        var check = await updater.CheckAsync(fromTray: true, Ct);
        var pinned = await updater.InstallPinnedAsync(Ct);

        Assert.Equal(KnowledgeOutcomeKind.NoSource, check.Kind);
        Assert.Equal(KnowledgeOutcomeKind.NoSource, pinned.Kind);
        Assert.Equal(0, asked);
        Assert.False(updater.HasSource);
        Assert.Equal(
            "No knowledge package in this test instance (e2e): give it one with tools\\dev-install.ps1 -Instance e2e -KnowledgeZip <zip>, or SwAgent.Bridge.exe --install-knowledge-zip <zip> --instance e2e.",
            service.Problem);
    }

    [Fact]
    public async Task A_local_zip_installs_without_review_and_the_same_zip_again_does_nothing()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        using var temp = new TempFolder();
        var zip = Path.Combine(temp.Path, "p.zip");
        KnowledgeRig.Release("2.1.0", changeScript: true).WriteZip(zip);

        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.Updater.InstallZipAsync(zip, Ct)).Kind);
        Assert.Equal(new CurrentState("2.1.0", "2.0.0", []).ToString(), rig.Current!.ToString());
        Assert.Equal(KnowledgeOutcomeKind.NothingToDo, (await rig.Updater.InstallZipAsync(zip, Ct)).Kind);

        // A pre-execution installation can regain its verified manifest from the original ZIP.
        var installed = rig.Current!;
        Assert.NotNull(installed.CurrentManifestSha256);
        (installed with { CurrentManifestSha256 = null }).Write(rig.Root.CurrentJsonPath);
        Assert.Equal(KnowledgeOutcomeKind.NothingToDo, (await rig.Updater.InstallZipAsync(zip, Ct)).Kind);
        Assert.Equal(installed.CurrentManifestSha256, rig.Current!.CurrentManifestSha256);

        var other = Path.Combine(temp.Path, "other.zip");
        KnowledgeRig.Release("2.1.0").WriteZip(other);
        Assert.Equal(KnowledgeOutcomeKind.Refused, (await rig.Updater.InstallZipAsync(other, Ct)).Kind);

        var faulty = KnowledgeRig.Release("2.2.0");
        faulty.Fault = PackageFault.UnlistedFile;
        faulty.WriteZip(other);
        var refused = await rig.Updater.InstallZipAsync(other, Ct);
        Assert.Equal(KnowledgeOutcomeKind.Refused, refused.Kind);
        Assert.Empty(rig.Folders().Staging);
        Assert.Equal("2.1.0", rig.Service.PackageVersion);
    }

    [Fact]
    public async Task An_unusable_current_falls_back_to_previous_and_is_skipped()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        await rig.CheckAsync();
        File.WriteAllText(Path.Combine(rig.Root.SkillsVersionDir("2.1.0"), "skills", "sw-macro-database", "manifest.json"), "{}");

        // A bridge started again: its first operation repairs.
        rig.NewUpdater(newProcess: true);
        await rig.Updater.InstallPinnedAsync(Ct);

        Assert.Equal(new CurrentState("2.0.0", null, ["2.1.0"]).ToString(), rig.Current!.ToString());
        Assert.Equal("2.0.0", rig.Service.PackageVersion);
        var notice = Assert.Single(rig.Notices, n => n.Kind == KnowledgeNoticeKind.CurrentUnusable);
        Assert.StartsWith("The knowledge package 2.1.0 cannot be used (", notice.Text, StringComparison.Ordinal);
        Assert.EndsWith("SW-Agent went back to 2.0.0.", notice.Text, StringComparison.Ordinal);
        Assert.Equal(["2.0.0"], rig.Folders().Skills);
    }

    [Fact]
    public async Task A_current_needing_a_newer_kit_with_no_usable_previous_falls_back_to_the_pinned_install()
    {
        await using var rig = await KnowledgeRig.StartAsync(installPinned: false);
        var newer = KnowledgeRig.Release("2.1.0");
        newer.MinKit = "0.2.0";
        TestPackages.Install(rig.Root, newer); // as an older bridge build would find it

        await rig.Updater.InstallPinnedAsync(Ct);

        Assert.Equal(new CurrentState("2.0.0", null, []).ToString(), rig.Current!.ToString());
        Assert.Equal("2.1.0", rig.Cache.Refused?.Version);
        Assert.Contains(rig.Notices, n => n.Kind == KnowledgeNoticeKind.CurrentUnusable && n.Text.Contains("needs SW-Agent with Kit 0.2.0 or later", StringComparison.Ordinal));
        Assert.Equal("2.0.0", rig.Service.PackageVersion);
    }

    [Fact]
    public async Task Lookups_running_while_installs_swap_packages_each_answer_whole_from_one_package()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        var a = KnowledgePackage.Load(rig.Root.SkillsVersionDir("2.0.0"));
        var variant = KnowledgeRig.Release("2.0.1");
        variant.Entries[0] = variant.Entries[0] with { Body = variant.Entries[0].Body + "\nVariant B.\n" };
        var b = KnowledgePackage.Load(variant.WriteFolder(rig.Root.SkillsVersionDir("2.0.1")));
        var whole = new[] { a, b }.Select(p => p.FindEntry("reading-01-read-the-title")!.Markdown).ToHashSet(StringComparer.Ordinal);
        using var stop = new CancellationTokenSource();
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            var calls = 0;
            while (!stop.IsCancellationRequested || calls < 50)
            {
                calls++;
                var search = rig.Service.DbSearch("title");
                var entry = rig.Service.DbEntry("reading-01-read-the-title", "full", CallerInfo.Windows);
                if (!search.Ok || !entry.Ok)
                    failures.Enqueue(search.ToJsonString() + entry.ToJsonString());
                else if (!whole.Contains((string)entry.ToJson()["markdown"]!))
                    failures.Enqueue("a mixed entry: " + entry.ToJsonString());
            }
        }, CancellationToken.None)).ToList();

        for (var i = 0; i < 40; i++)
            rig.Service.Switch(i % 2 == 0 ? b : a);
        await stop.CancelAsync();
        await Task.WhenAll(readers);

        Assert.Empty(failures);
    }

    [Fact]
    public async Task A_due_check_runs_after_the_start_delay()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var startDelay = TimeSpan.FromMinutes(2);
        await using var rig = await KnowledgeRig.StartAsync(shape: o => o with { StartDelay = startDelay }, time: clock);
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));

        rig.Updater.Start();

        await SwAgent.Bridge.Tests.Support.FakeWorkers.Until(() => rig.Log.Has("knowledge.scheduled"),
            TimeSpan.FromSeconds(30), "the startup release check to be scheduled");
        var dueAt = (clock.GetUtcNow() + startDelay).ToString("O", CultureInfo.InvariantCulture);
        Assert.Contains($"knowledge.scheduled {dueAt}", rig.Log.Lines);
        clock.Advance(startDelay - TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(rig.Feed.Requests, request => request.Path == "/releases/latest");
        clock.Advance(TimeSpan.FromSeconds(1));
        // The log, not the cache file: a reader of the file refuses the updater's replace of it, and it then checks again.
        await SwAgent.Bridge.Tests.Support.FakeWorkers.Until(
            () => rig.Log.Has("knowledge.checked"),
            TimeSpan.FromSeconds(30), "the scheduled check to install the release and record its completion");
        Assert.Equal("2.1.0", rig.Service.PackageVersion);
        Assert.False(rig.Log.Has("knowledge.cacheNotWritten"));

        // A timer callback can already be queued when a concurrent reschedule sets the next due date.
        var duplicate = await rig.Updater.CheckAsync(fromTray: false, Ct);

        Assert.Equal(KnowledgeOutcomeKind.NothingToDo, duplicate.Kind);
        Assert.Equal(1, rig.Feed.Requests.Count(r => r.Path == "/releases/latest")); // the next is a day later
    }

    [Fact]
    public async Task A_pinned_install_that_fails_at_start_is_tried_again_at_retry_after()
    {
        await using var rig = await KnowledgeRig.StartAsync(installPinned: false, shape: o => o with { RetryDelay = TimeSpan.FromMilliseconds(500) });
        rig.Feed.FailWith500 = true;

        rig.Updater.Start();
        await SwAgent.Bridge.Tests.Support.FakeWorkers.Until(() => rig.Cache.RetryAfter is not null, TimeSpan.FromSeconds(30), "the pinned install at start to fail");
        Assert.StartsWith("The knowledge package could not be installed: ", rig.Service.Problem, StringComparison.Ordinal);
        rig.Feed.FailWith500 = false;

        await SwAgent.Bridge.Tests.Support.FakeWorkers.Until(() => rig.Service.PackageVersion == "2.0.0", TimeSpan.FromSeconds(30), "the pinned install to be tried again");
        Assert.True(rig.Feed.Requests.Count(r => r.Path == "/releases/download/v2.0.0/sw-macro-database-2.0.0.zip") >= 2);
    }

    [Fact]
    public async Task An_unwritable_retry_cache_does_not_cause_a_rapid_retry_loop()
    {
        await using var rig = await KnowledgeRig.StartAsync(installPinned: false);
        Directory.CreateDirectory(rig.Root.KnowledgeUpdatePath);
        rig.Feed.FailWith500 = true;

        rig.Updater.Start();
        await SwAgent.Bridge.Tests.Support.FakeWorkers.Until(() => rig.Log.Has("knowledge.cacheNotWritten"),
            TimeSpan.FromSeconds(30), "the scheduled install to fail without writing the cache");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        Assert.Single(rig.Feed.Requests);
    }

    [Fact]
    public async Task A_check_whose_time_cannot_be_saved_is_not_made_again_at_once()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        File.Delete(rig.Root.KnowledgeUpdatePath);
        Directory.CreateDirectory(rig.Root.KnowledgeUpdatePath); // nothing can be written there

        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.CheckAsync()).Kind);
        Assert.True(rig.Log.Has("knowledge.cacheNotWritten"));
        var again = await rig.Updater.CheckAsync(fromTray: false, Ct);

        Assert.Equal(KnowledgeOutcomeKind.NothingToDo, again.Kind);
        Assert.Single(rig.Feed.Requests, request => request.Path == "/releases/latest");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_locked_current_file_or_index_does_not_remove_the_installed_package(bool lockIndex)
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.CheckAsync()).Kind);
        rig.NewUpdater(newProcess: true);
        var path = lockIndex
            ? KnowledgeIndex.PathFor(rig.Root, KnowledgePackage.Load(rig.Root.SkillsVersionDir("2.1.0")))
            : rig.Root.CurrentJsonPath;

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(KnowledgeOutcomeKind.Failed, (await rig.Updater.InstallPinnedAsync(Ct)).Kind);
            Assert.Equal(["2.0.0", "2.1.0"], rig.Folders().Skills);
            Assert.Null(rig.Cache.Refused);
            Assert.NotNull(rig.Cache.RetryAfter);
        }

        Assert.Equal("2.1.0", rig.Current?.Current);
        Assert.Empty(rig.Current!.Skipped);
        Assert.Equal(KnowledgeOutcomeKind.NothingToDo, (await rig.Updater.InstallPinnedAsync(Ct)).Kind);
        Assert.Equal("2.1.0", rig.Service.PackageVersion);
    }

    [Fact]
    public async Task A_locked_pending_release_is_kept_until_review_can_continue()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0", changeScript: true));
        Assert.Equal(KnowledgeOutcomeKind.Pending, (await rig.CheckAsync()).Kind);
        var releasePath = rig.Root.PendingReleasePath("2.1.0");
        var sha = PendingRelease.Read(releasePath).PackageSha256;
        using (File.Open(releasePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.NotNull(await rig.Updater.InstallPendingAsync("2.1.0", sha, Ct));
            Assert.Equal(["2.1.0", "2.1.0.release.json"], rig.Folders().Pending);
        }

        Assert.Null(await rig.Updater.InstallPendingAsync("2.1.0", sha, Ct));
    }

    [Theory]
    [InlineData("same-origin", true)]
    [InlineData("http", false)]
    [InlineData("loop", false)]
    public async Task Asset_redirects_follow_only_allowed_locations(string scenario, bool installs)
    {
        await using var rig = await KnowledgeRig.StartAsync();
        var release = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));
        rig.Feed.Latest = release;
        var asset = release.Assets[0];
        var path = "/releases/download/v2.1.0/" + asset.Name;
        rig.Feed.AddDownload("redirected", asset);
        var location = scenario == "same-origin" ? "/releases/download/redirected/" + asset.Name
            : scenario == "http" ? "http://example.invalid/test" : path;
        rig.Feed.Redirect(path, location);

        var result = await rig.CheckAsync();

        Assert.Equal(installs ? KnowledgeOutcomeKind.Installed : KnowledgeOutcomeKind.Failed, result.Kind);
        Assert.Contains(rig.Feed.Requests, request => request.Path == path && request.Status == 302);
        if (scenario == "http")
            Assert.Contains("not HTTPS", result.Text, StringComparison.Ordinal);
        if (scenario == "loop")
            Assert.Contains("too many redirects", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_latest_release_response_is_bounded()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"), new string('a', 1 << 20));

        Assert.Equal(KnowledgeOutcomeKind.Failed, (await rig.CheckAsync()).Kind);
        Assert.Null(rig.Cache.Refused);
        Assert.NotNull(rig.Cache.RetryAfter);
    }

    [Fact]
    public async Task An_oversized_pending_listing_preserves_the_update_failure_and_last_status()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        var previousStatus = rig.Updater.Status;
        var pending = rig.Root.SkillsPendingDir;
        Directory.CreateDirectory(pending);
        var limit = VerifierLimits.Default.MaxEntries;
        for (var i = 0; i <= limit; i++)
            File.Create(Path.Combine(pending, i.ToString(System.Globalization.CultureInfo.InvariantCulture))).Dispose();

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Failed, outcome.Kind);
        Assert.Contains($"The pending folder exceeds the {limit}-entry limit.", outcome.Text, StringComparison.Ordinal);
        Assert.Equal(previousStatus, rig.Updater.Status);
        Assert.True(rig.Log.Has("knowledge.statusNotRead"));
        Assert.Equal("2.0.0", rig.Service.PackageVersion);
    }

    [Fact]
    public async Task A_release_above_the_zip_entry_limit_is_refused_before_install()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        rig.NewUpdater(o => o with { Limits = VerifierLimits.Default with { MaxEntries = 1 } });
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0"));

        var outcome = await rig.CheckAsync();

        Assert.Equal(KnowledgeOutcomeKind.Refused, outcome.Kind);
        Assert.Contains("entries, more than 1", outcome.Text, StringComparison.Ordinal);
        AssertNothingInstalled(rig);
    }

    [Fact]
    public async Task A_case_alias_of_the_current_windows_package_cannot_replace_it()
    {
        await using var rig = await KnowledgeRig.StartAsync();
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Uses Windows's case-insensitive package storage.");
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0-BETA"));
        Assert.Equal(KnowledgeOutcomeKind.Installed, (await rig.CheckAsync()).Kind);
        var manifest = Path.Combine(rig.Root.SkillsVersionDir("2.1.0-BETA"), "package.json");
        var original = PackageVerifier.Sha256File(manifest);
        rig.Feed.Latest = FeedRelease.Of(KnowledgeRig.Release("2.1.0-beta"));

        Assert.Equal(KnowledgeOutcomeKind.Failed, (await rig.CheckAsync()).Kind);

        Assert.Equal("2.1.0-BETA", rig.Current!.Current);
        Assert.Equal(original, PackageVerifier.Sha256File(manifest));
        Assert.True(rig.Service.DbEntry("reading-01-read-the-title", "full", CallerInfo.Windows).Ok);
    }

    [Fact]
    public async Task A_redirect_to_another_https_origin_is_followed()
    {
        var pin = KnowledgePin.Compiled;
        var source = KnowledgeSource.For(null, null, pin)!;
        var redirect = new Uri("https://release-mirror.invalid/asset.zip");
        using var handler = new HttpsRedirectHandler(source.PinnedUrl, redirect);
        using var client = new ReleaseClient(source, handler, KnowledgeRig.BridgeVersion);
        using var temp = new TempFolder();
        var content = "fixture"u8.ToArray();

        var download = await client.DownloadAsync(source.PinnedUrl, content.Length, 1024, temp.Path, Ct);

        Assert.Equal([source.PinnedUrl, redirect], handler.Requests);
        Assert.Equal(content, File.ReadAllBytes(download.Path));
    }

    private sealed class HttpsRedirectHandler(Uri first, Uri redirect) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            var response = request.RequestUri == first
                ? new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = redirect } }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("fixture"u8.ToArray()) };
            return Task.FromResult(response);
        }
    }

    private static void AssertNothingInstalled(KnowledgeRig rig)
    {
        Assert.Equal(new CurrentState("2.0.0", null, []).ToString(), rig.Current!.ToString());
        Assert.Equal("2.0.0", rig.Service.PackageVersion);
        var (skills, pending, staging, _) = rig.Folders();
        Assert.Equal(["2.0.0"], skills);
        Assert.Empty(pending);
        Assert.Empty(staging);
    }

    private static void AssertTransient(KnowledgeRig rig, DateTimeOffset before)
    {
        AssertNothingInstalled(rig);
        Assert.Null(rig.Cache.Refused);
        Assert.InRange(rig.Cache.RetryAfter!.Value, before.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
        Assert.StartsWith("failed: ", rig.Cache.LastOutcome, StringComparison.Ordinal);
        Assert.DoesNotContain(rig.Notices, n => n.Kind != KnowledgeNoticeKind.Installed);
    }
}
