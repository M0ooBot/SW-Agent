using System.Globalization;
using System.IO;
using System.Net.Http;
using SwAgent.Bridge.Plugin;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Knowledge;

/// <summary>How a knowledge operation ended.</summary>
internal enum KnowledgeOutcomeKind
{
    /// <summary>Nothing newer to offer (or <c>304</c>).</summary>
    UpToDate,

    /// <summary>A package was installed.</summary>
    Installed,

    /// <summary>A release that changes scripts waits for review.</summary>
    Pending,

    /// <summary>A release was refused (its content is wrong).</summary>
    Refused,

    /// <summary>A transient failure: tried again at <c>retryAfter</c>.</summary>
    Failed,

    /// <summary>This bridge has no update source (a test instance without the fake feed).</summary>
    NoSource,

    /// <summary>Nothing to do (the pinned package or newer is installed; the zip is the current package).</summary>
    NothingToDo,
}

/// <summary>How a knowledge operation ended, in words for the tray, the log and the Debug pipe commands.</summary>
/// <param name="Kind">How.</param>
/// <param name="Text">What happened.</param>
internal sealed record KnowledgeOutcome(KnowledgeOutcomeKind Kind, string Text)
{
    public bool Announced { get; init; }
}

/// <summary>A balloon the knowledge side asks for (SPEC/03 §17), each once per version.</summary>
internal enum KnowledgeNoticeKind
{
    /// <summary>A package was installed.</summary>
    Installed,

    /// <summary>An update waits for review: the balloon's click opens the review.</summary>
    WaitingForReview,

    /// <summary>An update was refused.</summary>
    Refused,

    /// <summary>The current package cannot be used.</summary>
    CurrentUnusable,

    /// <summary>A plugin marketplace could not be regenerated.</summary>
    PluginFailed,

    /// <summary>A generated Codex marketplace has a newer source ready to refresh.</summary>
    PluginRefresh,
}

/// <summary>A knowledge balloon.</summary>
/// <param name="Kind">What it says.</param>
/// <param name="Version">The version it is about.</param>
/// <param name="Text">The balloon's text.</param>
/// <param name="Review">The verified version and digest for an actionable pending-package notice.</param>
internal sealed record KnowledgeNotice(KnowledgeNoticeKind Kind, string Version, string Text, KnowledgeReviewTarget? Review = null);

internal sealed record KnowledgeReviewTarget(string Version, string PackageSha256);

/// <summary>The knowledge state the tray, <c>sw_status</c> and <c>status.json</c> show (SPEC/03 §17).</summary>
/// <param name="Current">The version lookups answer from, or null.</param>
/// <param name="Previous">current.json's previous, or null.</param>
/// <param name="Pending">The version waiting for review, or null.</param>
/// <param name="Installing">The version being installed now, or null.</param>
/// <param name="LastCheck">When the last check ended, or null.</param>
/// <param name="LastOutcome">What it came to, or null.</param>
/// <param name="RollbackTo">The version Roll back would go to, or null when it is not offered.</param>
internal sealed record KnowledgeStatus(string? Current, string? Previous, string? Pending, string? Installing, DateTimeOffset? LastCheck, string? LastOutcome, string? RollbackTo)
{
    public KnowledgeReviewTarget? ReviewTarget { get; init; }

    /// <summary>Whether startup is still loading the initial package.</summary>
    public bool Loading { get; init; }

    /// <summary>Nothing known yet.</summary>
    public static readonly KnowledgeStatus None = new(null, null, null, null, null, null, null);

    /// <summary>
    /// The tray's status line (SPEC/03 §17): "Knowledge 2.0.0", with ", update 2.1.0 waiting for review" or ",
    /// installing 2.1.0…"; balloons vanish, so the pending state lives here.
    /// </summary>
    public string StatusLine =>
        Current is null
            ? Installing is not null ? $"Knowledge: installing {Installing}…"
                : Loading ? "Knowledge: loading…" : "Knowledge: none installed"
            : "Knowledge " + Current
                + (Installing is not null && Installing != Current ? $", installing {Installing}…"
                    : Pending is not null ? $", update {Pending} waiting for review" : "");
}

/// <summary>What a <see cref="KnowledgeUpdater"/> works with.</summary>
/// <param name="Pin">The pinned release (the floor).</param>
/// <param name="Kit">The running Kit version.</param>
/// <param name="BridgeVersion">The bridge version (User-Agent; a refusal is remembered per bridge version).</param>
internal sealed record KnowledgeUpdaterOptions(KnowledgePin Pin, SemanticVersion Kit, string BridgeVersion)
{
    /// <summary>Where releases come from; null for none (a test instance without the fake feed: no HTTP at all, SPEC/03 §2).</summary>
    public KnowledgeSource? Source { get; init; }

    /// <summary>The offline release bundle uses the same pin and verifier as the downloaded package.</summary>
    public string? BundledPinnedPath { get; init; }

    /// <summary>Makes the HTTP handler; called only when there is a source.</summary>
    public Func<HttpMessageHandler> Http { get; init; } = ReleaseClient.NewHandler;

    /// <summary>The verifier's limits.</summary>
    public VerifierLimits Limits { get; init; } = VerifierLimits.Default;

    /// <summary>How long after the start a due check runs (SPEC/03 §13.2: 2 minutes).</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How often releases are checked (24 h).</summary>
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromHours(24);

    /// <summary>How long after a transient failure it is tried again (1 h).</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How often the bridge checks for a stale local marketplace.</summary>
    public TimeSpan PluginCheckInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How long an operation waits for the knowledge lock; null until stopped (the bridge), 5 minutes for a CLI mode.</summary>
    public TimeSpan? LockWait { get; init; }

    /// <summary>CLI modes never remove an installed or pending package or its index.</summary>
    public bool Cli { get; init; }

    /// <summary>A Debug Kit override changes refusal identity while preserving the HTTP User-Agent.</summary>
    public string RefusalKey { get; init; } = BridgeVersion;

    /// <summary>The options of a bridge or CLI mode started with these options.</summary>
    /// <param name="options">The command line.</param>
    /// <returns>The options.</returns>
    public static KnowledgeUpdaterOptions ForBridge(BridgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pin = options.TestKnowledgePin is { } testPin ? KnowledgePin.Parse(testPin) : KnowledgePin.Compiled;
        // A refusal is remembered per bridge version (SPEC/03 §13.2): a Debug bridge given another Kit counts as another
        // bridge, so a minKit refusal is offered again under it (SPEC/03 §18.2).
        var bridge = BridgeVersions.Current().Bridge;
        return new KnowledgeUpdaterOptions(
            pin,
            options.TestKitVersion is { } kit ? SemanticVersion.Parse(kit) : BuiltKit.Version,
            bridge)
        {
            BundledPinnedPath = Release.ReleaseLifecycle.BundledKnowledge,
            RefusalKey = options.TestKitVersion is { } testKit ? $"{bridge} (Kit {testKit})" : bridge,
            Source = KnowledgeSource.For(options.Instance, options.TestKnowledgeFeed is { } feed ? new Uri(feed) : null, pin),
        };
    }
}

/// <summary>
/// The knowledge service of SPEC/03 §13 and §17 (R13-5): one background queue runs every knowledge operation (the
/// start-up load and pinned install, checks, installs, rollbacks) one at a time, each under the knowledge lock and
/// after the start-up repair; it owns the status line and the actions the tray and the Debug pipe commands both call,
/// so they work in a headless bridge too. Checks run 2 minutes after a start when the last is over 24 h old (else at
/// <c>lastCheck</c> + 24 h), after a transient failure at <c>retryAfter</c>, and when asked. A bridge with no source (a test
/// instance without <c>--test-knowledge-feed</c>) never makes an HTTP request.
/// </summary>
internal sealed class KnowledgeUpdater : IAsyncDisposable
{
    private readonly DataRoot _root;
    private readonly KnowledgeUpdaterOptions _options;
    private readonly KnowledgeService _service;
    private readonly KnowledgeStore _store;
    private readonly IBridgeLog _log;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _queue = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly HashSet<(KnowledgeNoticeKind, string)> _announced = [];
    private readonly ITimer _timer;
    private readonly ITimer _reloadTimer;
    private readonly ITimer _pluginTimer;
    private readonly PluginGenerator _pluginGenerator;
    private DateTimeOffset? _pluginRetryAt;
    private string? _pluginPackageHash;
    private FileSystemWatcher? _watcher;
    private RefusedRelease? _repairRefusal;
    private KnowledgeStatus _status = KnowledgeStatus.None with { Loading = true };
    private CurrentState _state = CurrentState.Empty;
    private string? _installing;
    private string? _pinnedFailure;
    private DateTimeOffset? _unsavedCheck;
    private DateTimeOffset? _retryAt;
    private DateTimeOffset _startedAt;
    private bool _started;
    private int _stopped;

    /// <summary>The knowledge service of a data root.</summary>
    /// <param name="root">The data root.</param>
    /// <param name="options">The pin, Kit, source and timings.</param>
    /// <param name="service">The lookups it switches.</param>
    /// <param name="log">The bridge log.</param>
    /// <param name="time">The clock.</param>
    public KnowledgeUpdater(DataRoot root, KnowledgeUpdaterOptions options, KnowledgeService service, IBridgeLog log, TimeProvider time)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _store = new KnowledgeStore(root, options.Pin, options.Kit, log, deletePackages: !options.Cli, limits: options.Limits);
        _timer = time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _reloadTimer = time.CreateTimer(_ => Reload(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _pluginTimer = time.CreateTimer(_ => CheckPlugin(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _pluginGenerator = PluginGenerator.ForThisBridge(log);
    }

    /// <summary>Raised, on any thread, when <see cref="Status"/> may have changed.</summary>
    public event Action? Changed;

    /// <summary>Raised, on any thread, with a balloon to show (each kind once per version).</summary>
    public event Action<KnowledgeNotice>? Notice;

    /// <summary>Raised, on any thread, when the user asks to review the pending update (tray item, balloon click); the review dialog (batch C3b) listens.</summary>
    public event Func<KnowledgeReviewTarget?, Task<bool>>? ReviewRequested;

    /// <summary>The knowledge state now.</summary>
    public KnowledgeStatus Status
    {
        get
        {
            lock (_gate)
                return _status;
        }
    }

    /// <summary>The tray's knowledge status line.</summary>
    public string StatusLine => Status.StatusLine;

    /// <summary>Whether this bridge has an update source.</summary>
    public bool HasSource => _options.Source is not null;

    /// <summary>
    /// Starts it, in the background: the first operation repairs the folders and loads the current package (or, with a
    /// source, installs the pinned one when the current is missing, unusable or older than the pin); then checks are
    /// scheduled.
    /// </summary>
    public void Start()
    {
        _startedAt = _time.GetUtcNow();
        Volatile.Write(ref _started, true);
        _ = Task.Run(async () =>
        {
            try
            {
                StartWatcher();
                var outcome = await RunAsync("start", async (repair, cancel) =>
                    _options.Source is not null && NeedsPinned(repair)
                        ? await PinnedCoreAsync(cancel).ConfigureAwait(false)
                        : new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, StatusLine), CancellationToken.None).ConfigureAwait(false);
                _log.Event("knowledge.started", outcome.Text);
            }
#pragma warning disable CA1031 // The bridge runs on without knowledge rather than not at all; the schedule tries again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.Event("knowledge.startError", ex.ToString());
                RecordFailure($"start failed: {ex.Message}");
            }
            Reschedule(atStart: true);
            SchedulePluginCheck();
        });
    }

    /// <summary>Checks for a new release now (tray Check for knowledge updates, the Debug <c>knowledge-check</c>); with no current package it installs the pinned one instead.</summary>
    /// <param name="fromTray">Whether the user asked (a transient failure is then said in a balloon, by the tray).</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>How it ended.</returns>
    public async Task<KnowledgeOutcome> CheckAsync(bool fromTray, CancellationToken cancellationToken = default)
    {
        var outcome = await RunAsync("check", (repair, cancel) => CheckCoreAsync(repair, scheduled: !fromTray, cancel),
            cancellationToken, scheduled: !fromTray).ConfigureAwait(false);
        _log.Event("knowledge.checked", $"{(fromTray ? "asked" : "scheduled")}: {outcome.Text}");
        Reschedule(atStart: false);
        return outcome;
    }

    /// <summary><c>--install-pinned-knowledge</c> (SPEC/03 §13.5): the pinned package, unless it or a newer one is current.</summary>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>How it ended.</returns>
    public Task<KnowledgeOutcome> InstallPinnedAsync(CancellationToken cancellationToken = default) =>
        RunAsync("install-pinned", (repair, cancel) => NeedsPinned(repair)
            ? PinnedCoreAsync(cancel)
            : Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, $"knowledge {repair.State.Current} is installed (the pin is {_options.Pin.Version.Text}); nothing to do")), cancellationToken);

    /// <summary>
    /// <c>--install-knowledge-zip</c> (Debug, SPEC/03 §13.5): §13.3 steps 3–6 on a local zip, then §13.4's install, no
    /// review. A zip of the current version installs nothing when it is the same package, and is refused when it is not.
    /// </summary>
    /// <param name="zipPath">The zip.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>How it ended.</returns>
    public Task<KnowledgeOutcome> InstallZipAsync(string zipPath, CancellationToken cancellationToken = default) =>
        RunAsync("install-zip", (repair, _) =>
        {
            try
            {
                var verified = PackageVerifier.Verify(_root, zipPath, null, _options.Kit, _options.Limits);
                var version = verified.Package.Version;
                if (version == repair.State.Current)
                {
                    var digest = verified.Package.PackageJsonSha256;
                    if (repair.Current?.PackageJsonSha256 != digest)
                    {
                        _store.EmptyStaging();
                        return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Refused, $"another package of version {version} is current; not replaced"));
                    }
                    if (repair.State.CurrentManifestSha256 is null)
                    {
                        var (next, _) = _store.Install(verified.Folder, version, repair.State, _service, digest);
                        SetState(next);
                    }
                    _store.EmptyStaging();
                    return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, $"knowledge {version} is installed already"));
                }
                SetInstalling(version);
                Install(verified.Folder, version, verified.Package.PackageJsonSha256, repair.State, $"Knowledge {version} installed");
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Installed, $"installed knowledge {version} from {zipPath}"));
            }
            catch (KnowledgeRefusedException ex)
            {
                _store.EmptyStaging();
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Refused, $"{zipPath} was refused: {ex.Message}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KnowledgeTransientException)
            {
                _store.EmptyStaging();
                RecordFailure($"{zipPath} was not installed: {ex.Message}");
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, $"{zipPath} was not installed: {ex.Message}"));
            }
            finally
            {
                SetInstalling(null);
            }
        }, cancellationToken);

    /// <summary>
    /// Installs the pending update (the review's Install, the Debug <c>knowledge-install-pending</c>): only when
    /// <c>skills.pending</c> holds exactly that version and <c>package.json</c> hash, every file's hash checked again
    /// (SPEC/03 §13.4).
    /// </summary>
    /// <param name="version">The version the review showed.</param>
    /// <param name="packageSha256">The <c>package.json</c> SHA-256 the review showed.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>Null once installed; else why not.</returns>
    public async Task<string?> InstallPendingAsync(string version, string packageSha256, CancellationToken cancellationToken = default)
    {
        var outcome = await RunAsync("install-pending", (repair, _) =>
        {
            // The caller may have lost the reply after the pointer committed.
            if (repair.State.Current == version && repair.State.CurrentManifestSha256 == packageSha256)
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Installed, $"installed {version}"));
            if (_store.ReadPendingPackage(version, packageSha256) is not { } pending)
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, "the pending update changed; open the review again"));
            try
            {
                SetInstalling(version);
                var folder = _store.StagePendingInstall(pending);
                Install(folder, version, packageSha256, repair.State, $"Knowledge updated to {version}");
                WriteCache(c => c with { LastOutcome = $"installed {version} (reviewed)" });
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Installed, $"installed {version}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KnowledgeTransientException or KnowledgePackageException or KnowledgeRefusedException)
            {
                RecordFailure($"{version} was not installed: {ex.Message}");
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, $"{version} was not installed: {ex.Message}"));
            }
            finally
            {
                SetInstalling(null);
            }
        }, cancellationToken).ConfigureAwait(false);
        return outcome.Kind == KnowledgeOutcomeKind.Installed ? null : outcome.Text;
    }

    /// <summary>The review's Later (the Debug <c>knowledge-later</c>): the pending update stays pending.</summary>
    /// <returns>The status line.</returns>
    public string Later()
    {
        _log.Event("knowledge.later", Status.Pending ?? "nothing pending");
        return StatusLine;
    }

    /// <summary>Tray Roll back knowledge (the Debug <c>knowledge-rollback</c>, SPEC/03 §13.4).</summary>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns>Null once rolled back; else why not.</returns>
    public async Task<string?> RollbackAsync(CancellationToken cancellationToken = default)
    {
        var outcome = await RunAsync("rollback", (repair, _) =>
        {
            try
            {
                var (state, package) = _store.Rollback(repair.State, _service);
                SetState(state);
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Installed, $"rolled back to {package.Version}"));
            }
            catch (Exception ex) when (ex is KnowledgePackageException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, ex.Message));
            }
        }, cancellationToken).ConfigureAwait(false);
        return outcome.Kind == KnowledgeOutcomeKind.Installed ? null : outcome.Text;
    }

    /// <summary>Tray Review knowledge update or balloon click.</summary>
    public void RequestReview() => _ = RequestReviewAsync();

    /// <summary>Opens the review for a pending release; the Debug pipe waits for the window.</summary>
    public async Task<bool> RequestReviewAsync(KnowledgeReviewTarget? expected = null)
    {
        var status = Status;
        if (status.Pending is not { } pending || (expected is not null && status.ReviewTarget != expected) ||
            ReviewRequested is not { } handlers)
            return false;
        _log.Event("knowledge.reviewRequested", pending);
        var opened = false;
        foreach (var handler in handlers.GetInvocationList().Cast<Func<KnowledgeReviewTarget?, Task<bool>>>())
            opened |= await handler(expected).ConfigureAwait(false);
        return opened;
    }

    /// <summary>Reads the current and pending files together under the knowledge lock.</summary>
    public async Task<(KnowledgeReview? Review, string? Error)> ReadReviewAsync(KnowledgeReviewTarget? expected = null)
    {
        KnowledgeReview? review = null;
        var outcome = await RunAsync("review", (repair, _) =>
        {
            if (_store.Pending() is not { } release)
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, "No update is pending."));
            if (expected is not null && expected != new KnowledgeReviewTarget(release.Version, release.PackageSha256))
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, "The notice's update is no longer pending."));
            if (_store.ReadPendingPackage(release.Version, release.PackageSha256) is not { } pending)
                return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, "The pending update changed. Check for updates again."));
            review = KnowledgeReview.Read(repair.Current, pending, release);
            return Task.FromResult(new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, $"Reviewing knowledge {review.Version}."));
        }, CancellationToken.None).ConfigureAwait(false);
        return (review, outcome.Kind == KnowledgeOutcomeKind.Failed ? outcome.Text : null);
    }

    /// <summary>Regenerates every configured plugin side under the same lock as package changes.</summary>
    public Task<KnowledgeOutcome> GeneratePluginAsync(CancellationToken cancellationToken = default) =>
        RunAsync("generate-plugin", (_, _) => Task.FromResult(RegeneratePlugin(force: true)), cancellationToken, regenerate: false);

    private KnowledgeOutcome RegeneratePlugin(bool force)
    {
        var package = _service.Package;
        var identity = package?.PackageJsonSha256;
        var version = package?.Version ?? "without knowledge";
        if (!force && _pluginRetryAt is { } retry && _pluginPackageHash == identity && retry > _time.GetUtcNow())
            return new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, "Plugin regeneration is waiting to retry.");

        _pluginPackageHash = identity;
        try
        {
            if (!force && !File.Exists(PluginSides.PathFor(_root)))
                return new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, "No plugin generation is configured.");
            var result = _pluginGenerator.GenerateSides(_root, package, staleOnly: !force);
            if (!result.Configured)
                return new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, "No plugin generation is configured.");
            if (result.Sides.Count == 0)
                return new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo,
                    force ? "No plugin marketplaces are selected." : "Plugin marketplaces are current.");
            var refresh = result.Sides.Where(side => side.RefreshCommand is not null).ToList();
            if (refresh.Count > 0)
            {
                var platforms = string.Join(" and ", refresh.Select(side => side.Side == PluginSides.CodexWindowsSide ? "Windows" : "WSL"));
                Announce(KnowledgeNoticeKind.PluginRefresh, version + "/" + identity + "/" + platforms,
                    $"Codex plugin source updated. Run {refresh[0].RefreshCommand} in {platforms}, then open a new session.");
            }
            var details = result.Sides.Select(side =>
                $"{side.Side}: {side.Detail}" +
                (side.Warning is not null ? $" ({side.Warning})" : string.Empty) +
                (side.RefreshCommand is not null ? $". Refresh with {side.RefreshCommand}, then open a new session." : string.Empty));
            foreach (var side in result.Sides.Where(side => side.Outcome != PluginSideOutcome.Generated || side.Warning is not null))
                Announce(KnowledgeNoticeKind.PluginFailed, version + "/" + side.Side,
                    $"Plugin {side.Side} needs regeneration. {side.Warning ?? side.Detail}");
            _pluginRetryAt = result.Sides.Any(side => side.Outcome != PluginSideOutcome.Generated || side.Warning is not null)
                ? _time.GetUtcNow() + _options.PluginCheckInterval : null;
            return new KnowledgeOutcome(result.AllGenerated ? KnowledgeOutcomeKind.NothingToDo : KnowledgeOutcomeKind.Failed, string.Join(Environment.NewLine, details));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PluginGenerationException)
        {
            _pluginRetryAt = _time.GetUtcNow() + _options.PluginCheckInterval;
            _log.Event("plugin.failed", ex.Message);
            Announce(KnowledgeNoticeKind.PluginFailed, version, $"The local plugins could not be regenerated. {ex.Message}");
            return new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, ex.Message);
        }
    }

    private void SchedulePluginCheck()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _stopped) == 0)
                _pluginTimer.Change(_options.PluginCheckInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void CheckPlugin() => _ = Task.Run(async () =>
    {
        try
        {
            await RunAsync("check-plugin", (_, _) => Task.FromResult(RegeneratePlugin(force: false)), CancellationToken.None,
                regenerate: false).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A background plugin check must leave the bridge running.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("plugin.checkFailed", ex.ToString());
        }
        finally
        {
            SchedulePluginCheck();
        }
    });

    /// <summary>Stops the schedule and waits (10 s at most) for the operation under way, which is cancelled.</summary>
    /// <returns>A task that ends when stopped.</returns>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _reloadTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _pluginTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        lock (_gate)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        if (await _queue.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
            _queue.Release();
        else
            _log.Event("knowledge.stopTimedOut", "an operation did not end within 10 s");
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _timer.DisposeAsync().ConfigureAwait(false);
        await _reloadTimer.DisposeAsync().ConfigureAwait(false);
        await _pluginTimer.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// When the next check is due (SPEC/03 §13.2): with no package at or above the pin, the pinned install now (or at
    /// <c>retryAfter</c> after a failure); after a transient failure at <c>retryAfter</c>; else, when the last check is
    /// missing, in the future or over a day old, now (at a start: <see cref="KnowledgeUpdaterOptions.StartDelay"/> after it);
    /// else a day after the last.
    /// </summary>
    /// <param name="cache">The update cache.</param>
    /// <param name="needsPinned">Whether the pinned install is due.</param>
    /// <param name="now">Now.</param>
    /// <param name="atStart">Whether the bridge has just started.</param>
    /// <param name="options">The timings.</param>
    /// <returns>When.</returns>
    internal static DateTimeOffset NextCheck(UpdateCache cache, bool needsPinned, DateTimeOffset now, bool atStart, KnowledgeUpdaterOptions options)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(options);
        if (cache.RetryAfter is { } retry)
            return retry <= now ? now : retry > now + options.RetryDelay ? now + options.RetryDelay : retry; // a clock set back does not stall it
        if (needsPinned)
            return now;
        if (cache.LastCheck is not { } last || last > now || now - last >= options.CheckInterval)
            return atStart ? now + options.StartDelay : now;
        return last + options.CheckInterval;
    }

    /// <summary>
    /// Why a release is not offered, or null when it is (SPEC/03 §13.2's order of decisions, after the tag parsed): offered
    /// only when newer than <c>current</c>, not in <c>skipped</c>, not at or below a pending version, and not the version
    /// this bridge version refused.
    /// </summary>
    /// <param name="version">The release's version.</param>
    /// <param name="state">current.json.</param>
    /// <param name="pending">The pending version, or null.</param>
    /// <param name="refused">The last refusal, or null.</param>
    /// <param name="bridgeVersion">This bridge's version.</param>
    /// <returns>The reason, or null.</returns>
    internal static string? WhyNotOffered(SemanticVersion version, CurrentState state, string? pending, RefusedRelease? refused, string bridgeVersion)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(state);
        if (state.Current is { } current && SemanticVersion.TryParse(current, out var installed) && !version.IsNewerThan(installed!))
            return $"not newer than the installed {current}";
        if (state.Skipped.Contains(version.Text, StringComparer.Ordinal))
            return "skipped (rolled back from, or found unusable)";
        if (pending is not null && SemanticVersion.TryParse(pending, out var waiting) && !version.IsNewerThan(waiting!))
            return $"not newer than {pending}, which waits for review";
        if (refused is not null && refused.Version == version.Text && refused.BridgeVersion == bridgeVersion)
            return $"refused before by this SW-Agent ({refused.Reason})";
        return null;
    }

    /// <summary>
    /// The release's asset, or why it cannot be used (SPEC/03 §13.2): exactly one asset named
    /// <c>sw-macro-database-&lt;version&gt;.zip</c>, <c>state: "uploaded"</c>, a <c>sha256:</c> digest of 64 lower-case hex
    /// digits, a size of at most the limit.
    /// </summary>
    /// <param name="release">The release.</param>
    /// <param name="version">Its version.</param>
    /// <param name="maxBytes">The largest asset.</param>
    /// <returns>The asset and its hash, or the problem.</returns>
    internal static (ReleaseAsset? Asset, string? Sha256, string? Problem) CheckAsset(ReleaseInfo release, SemanticVersion version, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(release);
        var name = KnowledgePin.AssetNameFor(version);
        var named = release.Assets.Where(a => a.Name == name).ToList();
        if (named.Count != 1)
            return (null, null, named.Count == 0 ? $"the release has no asset {name}" : $"the release has {named.Count} assets named {name}");
        var asset = named[0];
        if (asset.State != "uploaded")
            return (null, null, $"{name} is not uploaded yet (state '{asset.State}')");
        if (!KnowledgePin.TryParseDigest(asset.Digest, out var sha256))
            return (null, null, $"{name} has no sha256 digest (digest '{asset.Digest}')");
        if (asset.Size < 0 || asset.Size > maxBytes)
            return (null, null, $"{name} is {asset.Size} bytes, more than {maxBytes}");
        return (asset, sha256, null);
    }

    // The queue: one operation at a time, each under the knowledge lock, after the repair (SPEC/03 §13.1, §13.4).
    private async Task<KnowledgeOutcome> RunAsync(string what, Func<RepairOutcome, CancellationToken, Task<KnowledgeOutcome>> operation, CancellationToken cancellationToken, bool scheduled = false, bool regenerate = true)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var cancel = linked.Token;
        try
        {
            await _queue.WaitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Stopping();
        }
        try
        {
            lock (_gate)
            {
                if (scheduled && _retryAt is { } retry && retry > _time.GetUtcNow())
                    return new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, $"the scheduled retry is due at {Clock(retry)}");
            }
            using var held = await KnowledgeLock.AcquireAsync(_root.KnowledgeLockPath, _options.LockWait, cancel).ConfigureAwait(false);
            try
            {
                var repair = await Task.Run(Prepare, cancel).ConfigureAwait(false);
                var result = await operation(repair, cancel).ConfigureAwait(false);
                if (regenerate && !_options.Cli && !cancel.IsCancellationRequested)
                    RegeneratePlugin(force: false);
                return result;
            }
            finally
            {
                _store.EmptyStaging(); // what this operation downloaded or extracted and did not keep
            }
        }
        catch (TimeoutException ex)
        {
            RecordFailure(ex.Message);
            return new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, ex.Message);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Stopping();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KnowledgePackageException or KnowledgeTransientException or Microsoft.Data.Sqlite.SqliteException)
        {
            // The disk, or a package verified moments ago that no longer opens: nothing is recorded; the next operation repairs.
            _log.Event("knowledge.failed", $"{what}: {ex.Message}");
            RecordFailure($"{what} failed: {ex.Message}");
            return new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, $"{what} failed: {ex.Message}");
        }
        finally
        {
            try
            {
                RefreshStatus(); // before the next operation can change the folders
            }
            finally
            {
                _queue.Release();
            }
        }
    }

    private static KnowledgeOutcome Stopping() => new(KnowledgeOutcomeKind.Failed, "SW-Agent is stopping");

    // Under the lock: the repair, then lookups switched to what is current (or told why there is none).
    private RepairOutcome Prepare()
    {
        var repair = _store.Repair(_service.Package);
        SetState(repair.State);
        if (repair.Unusable is { } unusable)
        {
            if (repair.NeedsNewerKit)
            {
                _repairRefusal = new RefusedRelease(unusable.Version, unusable.Reason, _options.RefusalKey);
                WriteCache(c => c with { Refused = _repairRefusal });
            }
            var then = repair.Current is not null ? $"SW-Agent went back to {repair.Current.Version}"
                : _options.Source is not null ? $"SW-Agent installs {_options.Pin.Version.Text}"
                : "no other package is installed";
            Announce(KnowledgeNoticeKind.CurrentUnusable, unusable.Version, $"The knowledge package {unusable.Version} cannot be used ({unusable.Reason}); {then}.");
        }
        if (repair.Current is { } current)
        {
            if (!_service.IsCurrent(current, repair.State.CurrentManifestSha256))
            {
                _service.Switch(current, repair.State.CurrentManifestSha256);
                _log.Event("knowledge.loaded", current.Version);
            }
        }
        else
        {
            _service.Unavailable(NoPackageProblem());
        }
        _store.Cleanup(repair.State, _service.ProtectedVersions(), repair.HasKnownState);
        return repair;
    }

    private bool NeedsPinned(RepairOutcome repair) =>
        repair.Current is null || _options.Pin.Version.IsNewerThan(SemanticVersion.Parse(repair.Current.Version));

    private string NoPackageProblem()
    {
        if (_options.Source is null)
        {
            return _root.Instance is { } instance
                ? $"No knowledge package in this test instance ({instance}): give it one with tools\\dev-install.ps1 -Instance {instance} -KnowledgeZip <zip>, or SwAgent.Bridge.exe --install-knowledge-zip <zip> --instance {instance}."
                : "No knowledge package is installed. Install SW-Agent's knowledge with tools\\dev-install.ps1.";
        }
        lock (_gate)
        {
            return _pinnedFailure is { } why
                ? $"The knowledge package could not be installed: {why}. Check the network, or run tools\\dev-install.ps1."
                : "The knowledge package is being installed; try again in a minute.";
        }
    }

    // SPEC/03 §13.5: the pinned asset by its direct URL, its SHA-256 the pin's, §13.3 steps 3-6, no review, §13.4's install.
    private async Task<KnowledgeOutcome> PinnedCoreAsync(CancellationToken cancel)
    {
        if (_options.Source is not { } source)
            return new KnowledgeOutcome(KnowledgeOutcomeKind.NoSource, NoPackageProblem());
        var pin = _options.Pin;
        lock (_gate)
            _pinnedFailure = null;
        SetInstalling(pin.Version.Text);
        if (!_service.IsLoaded)
            _service.Unavailable(NoPackageProblem());
        try
        {
            var zipPath = _options.BundledPinnedPath;
            if (zipPath is null)
            {
                using var client = new ReleaseClient(source, _options.Http(), _options.BridgeVersion);
                var download = await client.DownloadAsync(source.PinnedUrl, null, _options.Limits.MaxAssetBytes, _root.SkillsStagingDir, cancel).ConfigureAwait(false);
                if (download.Sha256 != pin.Sha256)
                    throw new KnowledgeRefusedException($"the pinned package's SHA-256 is {download.Sha256}, not the pin's {pin.Sha256}");
                zipPath = download.Path;
            }
            var verified = await Task.Run(() => PackageVerifier.Verify(_root, zipPath, pin.Version, _options.Kit, _options.Limits, pin.Sha256), cancel).ConfigureAwait(false);
            CurrentState state;
            lock (_gate)
                state = _state;
            var announced = await Task.Run(() => Install(verified.Folder, pin.Version.Text, verified.Package.PackageJsonSha256, state, $"Knowledge {pin.Version.Text} installed"), cancel).ConfigureAwait(false);
            lock (_gate)
                _pinnedFailure = null;
            ClearRetry();
            WriteCache(c => c with { LastOutcome = $"installed the pinned {pin.Version.Text}", RetryAfter = null });
            return new KnowledgeOutcome(KnowledgeOutcomeKind.Installed, $"installed the pinned knowledge {pin.Version.Text}") { Announced = announced };
        }
        catch (Exception ex) when (ex is KnowledgeRefusedException or KnowledgeTransientException or IOException or UnauthorizedAccessException)
        {
            var why = ex.Message;
            lock (_gate)
                _pinnedFailure = why;
            _log.Event("knowledge.pinnedFailed", why);
            if (!_service.IsLoaded)
                _service.Unavailable(NoPackageProblem());
            var retry = RecordFailure($"the pinned install failed: {why}");
            return new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, $"the pinned knowledge {pin.Version.Text} was not installed: {why}; tried again at {Clock(retry)}");
        }
        finally
        {
            SetInstalling(null);
        }
    }

    // SPEC/03 §13.2-§13.3.
    private async Task<KnowledgeOutcome> CheckCoreAsync(RepairOutcome repair, bool scheduled, CancellationToken cancel)
    {
        if (_options.Source is not { } source)
            return new KnowledgeOutcome(KnowledgeOutcomeKind.NoSource, "this test instance has no update source (a Debug bridge checks only with --test-knowledge-feed)");
        if (NeedsPinned(repair))
            return await PinnedCoreAsync(cancel).ConfigureAwait(false);

        var cache = ReadCache();
        var now = _time.GetUtcNow();
        // A callback queued before a reschedule can run after another check refreshed the cache.
        if (scheduled && cache.RetryAfter is null && NextCheck(cache, needsPinned: false, now, atStart: false, _options) > now)
            return new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, "the next scheduled release check is not due yet");
        using var client = new ReleaseClient(source, _options.Http(), _options.BridgeVersion);
        LatestAnswer answer;
        try
        {
            answer = await client.LatestAsync(cache.Release is null ? null : cache.ETag, cancel).ConfigureAwait(false);
        }
        catch (KnowledgeTransientException ex)
        {
            return Transient(ex.Message);
        }
        var release = answer.Release ?? (cache.ETag is null ? null : cache.Release);
        if (release is null)
            return Transient("the release server returned 304 without a cached release");

        if (!KnowledgePin.TryParseTag(release.Tag, out var version))
        {
            _log.Event("knowledge.tagIgnored", $"the latest release's tag '{release.Tag}' is not v<SemVer>; ignored");
            return End(answer.ETag, release, $"the latest release ({release.Tag}) is not a version; ignored", KnowledgeOutcomeKind.UpToDate);
        }
        var refused = _repairRefusal?.Version == version!.Text ? _repairRefusal : cache.Refused;
        if (WhyNotOffered(version, repair.State, _store.PendingVersion(), refused, _options.RefusalKey) is { } notOffered)
            return End(answer.ETag, release, $"{release.Tag} not offered: {notOffered}", KnowledgeOutcomeKind.UpToDate);
        var (asset, sha256, problem) = CheckAsset(release, version!, _options.Limits.MaxAssetBytes);
        if (problem is not null)
            return Transient($"{release.Tag}: {problem}");

        try
        {
            if (!Uri.TryCreate(asset!.Url, UriKind.Absolute, out var url) || !source.Allows(url))
                return Transient($"{release.Tag}: the asset's URL '{asset.Url}' is not HTTPS");
            var download = await client.DownloadAsync(url, asset.Size, _options.Limits.MaxAssetBytes, _root.SkillsStagingDir, cancel).ConfigureAwait(false);
            if (download.Size != asset.Size || download.Sha256 != sha256)
                throw new KnowledgeRefusedException($"the download's SHA-256 is {download.Sha256}, not the release's digest {sha256}");
            var verified = await Task.Run(() => PackageVerifier.Verify(_root, download.Path, version, _options.Kit, _options.Limits, sha256), cancel).ConfigureAwait(false);
            if (ScriptChange.Between(repair.Current, verified.Package) is { Count: > 0 } changes)
            {
                var record = new PendingRelease(version!.Text, release, asset, verified.Package.PackageJsonSha256);
                await Task.Run(() => _store.MakePending(verified, record), cancel).ConfigureAwait(false);
                var announced = Announce(KnowledgeNoticeKind.WaitingForReview, version.Text, $"Knowledge update {version.Text} changes scripts: review it.",
                    new KnowledgeReviewTarget(record.Version, record.PackageSha256));
                return End(answer.ETag, release, $"{version.Text} waits for review ({string.Join(", ", changes.Select(c => $"{c.Id} {c.Kind.ToString().ToLowerInvariant()}"))})", KnowledgeOutcomeKind.Pending) with { Announced = announced };
            }
            SetInstalling(version!.Text);
            var announcedInstall = await Task.Run(() => Install(verified.Folder, version.Text, verified.Package.PackageJsonSha256, repair.State, $"Knowledge updated to {version.Text}"), cancel).ConfigureAwait(false);
            return End(answer.ETag, release, $"installed {version.Text}", KnowledgeOutcomeKind.Installed) with { Announced = announcedInstall };
        }
        catch (KnowledgeRefusedException ex)
        {
            _log.Event("knowledge.refused", $"{version!.Text}: {ex.Message}");
            var announced = Announce(KnowledgeNoticeKind.Refused, version.Text, $"Knowledge update {version.Text} was refused: {ex.Message}.");
            return End(answer.ETag, release, $"refused {version.Text}: {ex.Message}", KnowledgeOutcomeKind.Refused, new RefusedRelease(version.Text, ex.Message, _options.RefusalKey)) with { Announced = announced };
        }
        catch (Exception ex) when (ex is KnowledgeTransientException or IOException or UnauthorizedAccessException)
        {
            return Transient($"{release.Tag}: {ex.Message}");
        }
        finally
        {
            SetInstalling(null);
        }
    }

    // An install (SPEC/03 §13.4), with its balloon.
    private bool Install(string folder, string version, string verifiedManifestSha256, CurrentState state, string balloon)
    {
        var (next, _) = _store.Install(folder, version, state, _service, verifiedManifestSha256);
        SetState(next);
        return Announce(KnowledgeNoticeKind.Installed, version, balloon + ".");
    }

    // The release reached an end state (installed, pending, refused, not offered): the ETag is stored (SPEC/03 §13.2).
    private KnowledgeOutcome End(string? etag, ReleaseInfo release, string outcome, KnowledgeOutcomeKind kind, RefusedRelease? refused = null)
    {
        var now = _time.GetUtcNow();
        ClearRetry();
        SavedCheck(now, WriteCache(c => new UpdateCache(etag, now, outcome, null, refused ?? c.Refused) { Release = release }));
        return new KnowledgeOutcome(kind, outcome);
    }

    // SPEC/03 §13.2: nothing refused, the ETag not stored, retryAfter in an hour, logged; the tray says it only when asked.
    private KnowledgeOutcome Transient(string why)
    {
        var retry = RecordFailure($"failed: {why}", checkedForRelease: true);
        _log.Event("knowledge.checkFailed", $"{why}; tried again at {retry:O}");
        return new KnowledgeOutcome(KnowledgeOutcomeKind.Failed, $"the knowledge check failed: {why}; tried again at {Clock(retry)}");
    }

    private DateTimeOffset RecordFailure(string outcome, bool checkedForRelease = false)
    {
        var now = _time.GetUtcNow();
        var retry = now + _options.RetryDelay;
        lock (_gate)
            _retryAt = retry;
        var written = WriteCache(c => c with { LastCheck = checkedForRelease ? now : c.LastCheck, LastOutcome = outcome, RetryAfter = retry });
        if (checkedForRelease)
            SavedCheck(now, written);
        return retry;
    }

    private void ClearRetry()
    {
        lock (_gate)
            _retryAt = null;
    }

    private static string Clock(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    private bool WriteCache(Func<UpdateCache, UpdateCache> change)
    {
        try
        {
            change(UpdateCache.Read(_root.KnowledgeUpdatePath, _log)).Write(_root.KnowledgeUpdatePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Event("knowledge.cacheNotWritten", ex.Message);
            return false;
        }
    }

    // A release check whose time the file would not take (another program reading it, say) is remembered here, or it
    // would be due again at once.
    private void SavedCheck(DateTimeOffset at, bool written)
    {
        lock (_gate)
            _unsavedCheck = written ? null : at;
    }

    private UpdateCache ReadCache()
    {
        var cache = UpdateCache.Read(_root.KnowledgeUpdatePath, _log);
        lock (_gate)
            return _unsavedCheck is { } at && (cache.LastCheck is not { } saved || at > saved)
                ? cache with { LastCheck = at, RetryAfter = _retryAt }
                : cache;
    }

    private bool Announce(KnowledgeNoticeKind kind, string version, string text, KnowledgeReviewTarget? review = null)
    {
        lock (_gate)
        {
            if (!_announced.Add((kind, version)))
                return false;
        }
        _log.Event("knowledge.notice", text);
        var listener = Notice;
        listener?.Invoke(new KnowledgeNotice(kind, version, text, review));
        return listener is not null;
    }

    private void SetState(CurrentState state)
    {
        lock (_gate)
            _state = state;
    }

    private void SetInstalling(string? version)
    {
        lock (_gate)
        {
            if (_installing == version)
                return;
            _installing = version;
        }
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        KnowledgeStatus next;
        try
        {
            var cache = UpdateCache.Read(_root.KnowledgeUpdatePath, _log);
            var pending = _store.Pending();
            CurrentState state;
            lock (_gate)
                state = _state;
            var rollbackTo = _store.RollbackTarget(state);
            lock (_gate)
            {
                next = new KnowledgeStatus(_service.PackageVersion, _state.Previous, pending?.Version, _installing, cache.LastCheck, cache.LastOutcome, rollbackTo)
                {
                    ReviewTarget = pending is null ? null : new KnowledgeReviewTarget(pending.Version, pending.PackageSha256),
                };
                if (next == _status)
                    return;
                _status = next;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KnowledgePackageException)
        {
            _log.Event("knowledge.statusNotRead", ex.Message); // the last status stays; the next operation reads it again
            return;
        }
        Changed?.Invoke();
    }

    private void StartWatcher()
    {
        if (_options.Cli)
            return;
        try
        {
            Directory.CreateDirectory(_root.SkillsDir);
            lock (_gate)
            {
                if (_watcher is not null || Volatile.Read(ref _stopped) != 0)
                    return;
                var watcher = new FileSystemWatcher(_root.SkillsDir, Path.GetFileName(_root.CurrentJsonPath))
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                };
                watcher.Changed += (_, _) => ScheduleReload(TimeSpan.FromMilliseconds(100));
                watcher.Created += (_, _) => ScheduleReload(TimeSpan.FromMilliseconds(100));
                watcher.Deleted += (_, _) => ScheduleReload(TimeSpan.FromMilliseconds(100));
                watcher.Renamed += (_, _) => ScheduleReload(TimeSpan.FromMilliseconds(100));
                watcher.Error += (_, _) => ScheduleReload(TimeSpan.FromMilliseconds(100));
                try
                {
                    watcher.EnableRaisingEvents = true;
                    _watcher = watcher;
                }
                catch
                {
                    watcher.Dispose();
                    throw;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Event("knowledge.watchFailed", ex.Message);
            ScheduleReload(_options.RetryDelay);
        }
    }

    private void ScheduleReload(TimeSpan delay)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _stopped) == 0)
                _reloadTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    // An external installer may commit more than once while the bridge is busy. The queued reload
    // reads the latest committed state under the same lock used by those installers.
    private void Reload() => _ = Task.Run(async () =>
    {
        try
        {
            StartWatcher();
            var outcome = await RunAsync("reload", (_, _) => Task.FromResult(
                new KnowledgeOutcome(KnowledgeOutcomeKind.NothingToDo, StatusLine)), CancellationToken.None).ConfigureAwait(false);
            if (outcome.Kind == KnowledgeOutcomeKind.Failed)
                ScheduleReload(_options.RetryDelay);
            Reschedule(atStart: false);
        }
#pragma warning disable CA1031 // Background reloads must leave the bridge running.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("knowledge.reloadError", ex.ToString());
            RecordFailure($"reload failed: {ex.Message}");
            ScheduleReload(_options.RetryDelay);
        }
    });

    private void Reschedule(bool atStart)
    {
        if (_options.Source is null || !Volatile.Read(ref _started) || Volatile.Read(ref _stopped) != 0)
            return;
        var now = _time.GetUtcNow();
        var needsPinned = Status.Current is not { } current || !SemanticVersion.TryParse(current, out var installed) || _options.Pin.Version.IsNewerThan(installed!);
        var due = NextCheck(ReadCache(), needsPinned, now, atStart, _options);
        if (due < _startedAt + _options.StartDelay && !needsPinned)
            due = _startedAt + _options.StartDelay;
        try
        {
            lock (_gate)
            {
                if (_retryAt is { } retry && retry > due)
                    due = retry;
                _timer.Change(due <= now ? TimeSpan.Zero : due - now, Timeout.InfiniteTimeSpan);
            }
            _log.Event("knowledge.scheduled", due.ToString("O", CultureInfo.InvariantCulture));
        }
        catch (ObjectDisposedException)
        {
            // stopped meanwhile
        }
    }

    // A due check (the timer's thread): nothing may escape it.
    private void OnTimer() => _ = Task.Run(async () =>
    {
        try
        {
            await CheckAsync(fromTray: false).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A scheduled check must never end the bridge.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _log.Event("knowledge.checkError", ex.ToString());
            RecordFailure($"check failed: {ex.Message}");
            Reschedule(atStart: false);
        }
    });
}
