using System.Collections.Concurrent;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Tests.Shared;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>
/// A data root with a knowledge updater and its lookups, fed by a fake feed (SPEC/03 §13.6) that serves the pinned
/// package (<see cref="TestPackageBuilder.Standard"/> 2.0.0 by default) at its download path, the test pin naming its
/// digest. No timers run unless a test starts the updater.
/// </summary>
internal sealed class KnowledgeRig : IAsyncDisposable
{
    public const string BridgeVersion = "0.1.0-test";

    private readonly TempFolder _temp = new();

    private KnowledgeRig(FakeKnowledgeFeed feed, TestPackageBuilder pinned, string? instance)
    {
        Feed = feed;
        Root = new DataRoot(Path.Combine(_temp.Path, "data"), instance);
        var bytes = pinned.ZipBytes();
        Pin = KnowledgePin.Parse($"v{pinned.Version} sha256:{TestPackageBuilder.Sha256(bytes)}");
        Feed.AddDownload(Pin.Tag, new FeedAsset(Pin.AssetName, bytes));
        Service = new KnowledgeService(Root, null);
    }

    public FakeKnowledgeFeed Feed { get; }

    public DataRoot Root { get; }

    public KnowledgePin Pin { get; }

    public KnowledgeService Service { get; private set; }

    public MemoryLog Log { get; } = new();

    public ConcurrentQueue<KnowledgeNotice> Notices { get; } = new();

    public KnowledgeUpdater Updater { get; private set; } = null!;

    /// <summary>The updater's options: the test pin, Kit 0.1.0, the feed as the source.</summary>
    public KnowledgeUpdaterOptions Options => new(Pin, SemanticVersion.Parse("0.1.0"), BridgeVersion) { Source = KnowledgeSource.Feed(Feed.Url, Pin) };

    public CurrentState? Current => CurrentState.Read(Root.CurrentJsonPath);

    public UpdateCache Cache => UpdateCache.Read(Root.KnowledgeUpdatePath, Log);

    /// <summary>A rig; with <paramref name="installPinned"/> the pinned package is installed through the updater first.</summary>
    public static async Task<KnowledgeRig> StartAsync(bool installPinned = true, Func<KnowledgeUpdaterOptions, KnowledgeUpdaterOptions>? shape = null,
        TestPackageBuilder? pinned = null, string? instance = null, TimeProvider? time = null)
    {
        var rig = new KnowledgeRig(FakeKnowledgeFeed.Start(), pinned ?? TestPackageBuilder.Standard("2.0.0"), instance);
        rig.NewUpdater(shape, time: time);
        if (installPinned)
        {
            var outcome = await rig.Updater.InstallPinnedAsync(TestContext.Current.CancellationToken);
            Assert.True(outcome.Kind == KnowledgeOutcomeKind.Installed, outcome.Text);
        }
        return rig;
    }

    /// <summary>Replaces the updater, with other options; with <paramref name="newProcess"/> its lookups too, as a bridge started again has nothing loaded.</summary>
    public KnowledgeUpdater NewUpdater(Func<KnowledgeUpdaterOptions, KnowledgeUpdaterOptions>? shape = null, bool newProcess = false,
        TimeProvider? time = null)
    {
        if (Updater is not null)
            Task.Run(async () => await Updater.DisposeAsync()).GetAwaiter().GetResult();
        if (newProcess)
        {
            Service.Dispose();
            Service = new KnowledgeService(Root, null);
        }
        Updater = new KnowledgeUpdater(Root, (shape ?? (o => o))(Options), Service, Log, time ?? TimeProvider.System);
        Updater.Notice += Notices.Enqueue;
        return Updater;
    }

    public Task<KnowledgeOutcome> CheckAsync() => Updater.CheckAsync(fromTray: true, TestContext.Current.CancellationToken);

    /// <summary>A release of the standard package at a version, its first script changed or not.</summary>
    public static TestPackageBuilder Release(string version, bool changeScript = false)
    {
        var builder = TestPackageBuilder.Standard(version);
        if (changeScript)
            builder.Scripts[0] = builder.Scripts[0] with { Code = builder.Scripts[0].Code + "// changed in " + version + "\n" };
        return builder;
    }

    /// <summary>The installed package folders, the pending entries, what staging holds, and the index files.</summary>
    public (string[] Skills, string[] Pending, string[] Staging, string[] Index) Folders() => (
        Names(Root.SkillsDir, directories: true),
        Directory.Exists(Root.SkillsPendingDir) ? [.. Directory.EnumerateFileSystemEntries(Root.SkillsPendingDir).Select(Path.GetFileName).Order(StringComparer.Ordinal)!] : [],
        Directory.Exists(Root.SkillsStagingDir) ? [.. Directory.EnumerateFileSystemEntries(Root.SkillsStagingDir).Select(Path.GetFileName)!] : [],
        Names(Root.IndexDir, directories: false));

    public async ValueTask DisposeAsync()
    {
        await Updater.DisposeAsync();
        Service.Dispose();
        await Feed.DisposeAsync();
        _temp.Dispose();
    }

    private static string[] Names(string folder, bool directories) =>
        !Directory.Exists(folder) ? [] : [.. (directories ? Directory.EnumerateDirectories(folder) : Directory.EnumerateFiles(folder)).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];
}
