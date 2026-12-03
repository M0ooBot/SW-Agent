using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Tests.Shared;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>
/// The knowledge folders (SPEC/03 §13.1, §13.4): the start-up repair's cases, the index sweep, renames with retries,
/// current.json and the update cache; and the pure rules of §13.2 (offering, the asset, the schedule) and the
/// script-set comparison of §13.3.
/// </summary>
public sealed class KnowledgeStoreTests : IDisposable
{
    private static readonly KnowledgePin Pin = KnowledgePin.Parse("v2.0.0 sha256:" + new string('a', 64));
    private static readonly SemanticVersion Kit = SemanticVersion.Parse("0.1.0");
    private readonly TempFolder _temp = new();
    private readonly MemoryLog _log = new();
    private readonly DataRoot _root;
    private readonly KnowledgeStore _store;

    public KnowledgeStoreTests()
    {
        _root = new DataRoot(Path.Combine(_temp.Path, "data"));
        _store = new KnowledgeStore(_root, Pin, Kit, _log) { Pause = TimeSpan.FromMilliseconds(1) };
    }

    public void Dispose() => _temp.Dispose();

    private string Installed(string version, TestPackageBuilder? builder = null) =>
        (builder ?? TestPackageBuilder.Standard(version)).WriteFolder(_root.SkillsVersionDir(version));

    private void Pending(string version, bool folder = true, bool release = true)
    {
        if (folder)
            TestPackageBuilder.Standard(version).WriteFolder(_root.PendingVersionDir(version));
        if (release)
        {
            new PendingRelease(version, new ReleaseInfo("v" + version, "notes", null, []), new ReleaseAsset($"sw-macro-database-{version}.zip", "uploaded", 1, null, "https://x/y.zip"), new string('c', 64))
                .Write(_root.PendingReleasePath(version));
        }
    }

    private static string[] Entries(string folder) =>
        Directory.Exists(folder) ? [.. Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal)!] : [];

    [Fact]
    public void Current_json_round_trips_and_a_broken_one_is_an_error()
    {
        var state = new CurrentState("2.1.0", "2.0.0", ["1.9.0"]);
        state.Write(_root.CurrentJsonPath);
        Assert.Equal("""{"schema":1,"current":"2.1.0","previous":"2.0.0","skipped":["1.9.0"]}""", File.ReadAllText(_root.CurrentJsonPath).TrimEnd());
        Assert.Equal(state.ToString(), CurrentState.Read(_root.CurrentJsonPath)!.ToString());
        Assert.Null(CurrentState.Read(Path.Combine(_temp.Path, "none.json")));

        foreach (var broken in new[] { "{", "[]", """{"schema":2,"current":null,"previous":null,"skipped":[]}""", """{"schema":1,"current":"v2","previous":null,"skipped":[]}""", """{"schema":1,"current":null,"previous":null}""" })
        {
            File.WriteAllText(_root.CurrentJsonPath, broken);
            Assert.Throws<KnowledgePackageException>(() => CurrentState.Read(_root.CurrentJsonPath));
        }
    }

    [Fact]
    public void The_update_cache_round_trips_and_a_broken_one_is_empty()
    {
        var when = new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
        var cache = new UpdateCache("\"abc\"", when, "installed 2.1.0", when.AddHours(1), new RefusedRelease("2.2.0", "bad hash", "0.1.0"));
        cache.Write(_root.KnowledgeUpdatePath);
        Assert.Equal(cache, UpdateCache.Read(_root.KnowledgeUpdatePath, _log));

        File.WriteAllText(_root.KnowledgeUpdatePath, "not json");
        Assert.Equal(UpdateCache.Empty, UpdateCache.Read(_root.KnowledgeUpdatePath, _log));
        Assert.True(_log.Has("knowledge.cacheUnreadable"));
    }

    private RepairOutcome Repair()
    {
        var repair = _store.Repair(null);
        _store.Cleanup(repair.State, new HashSet<string>(), repair.HasKnownState);
        return repair;
    }

    [Fact]
    public void The_repair_empties_staging_and_clears_broken_pending_entries()
    {
        Installed("2.0.0");
        new CurrentState("2.0.0", null, []).Write(_root.CurrentJsonPath);
        Directory.CreateDirectory(Path.Combine(_root.SkillsStagingDir, "2.1.0", "skills"));
        File.WriteAllText(Path.Combine(_root.SkillsStagingDir, "x.download"), "partial");
        Pending("2.1.0", release: false);   // a folder without its release file
        Pending("2.2.0", folder: false);    // a release file without its folder
        Pending("1.9.0");                   // at or below current
        File.WriteAllText(Path.Combine(_root.SkillsPendingDir, "stray.txt"), "?");

        var repair = Repair();

        Assert.Equal("2.0.0", repair.Current?.Version);
        Assert.Null(repair.Unusable);
        Assert.Empty(Entries(_root.SkillsStagingDir));
        Assert.Empty(Entries(_root.SkillsPendingDir));
    }

    [Fact]
    public void The_repair_keeps_only_the_newest_pending_package()
    {
        Installed("2.0.0");
        new CurrentState("2.0.0", null, []).Write(_root.CurrentJsonPath);
        Pending("2.1.0");
        Pending("2.2.0");

        Repair();

        Assert.Equal(["2.2.0", "2.2.0.release.json"], Entries(_root.SkillsPendingDir));
        Assert.Equal("2.2.0", _store.PendingVersion());
    }

    [Fact]
    public void The_repair_trusts_current_json_and_deletes_unnamed_packages()
    {
        Installed("2.0.0");
        Installed("2.1.0");
        Installed("1.0.0");
        Directory.CreateDirectory(_root.SkillsVersionDir("0.0.0+ddb14e8")); // Phase B's schema-1 folder
        new CurrentState("2.1.0", "2.0.0", []).Write(_root.CurrentJsonPath);

        var repair = Repair();

        Assert.Equal("2.1.0", repair.Current?.Version);
        Assert.Equal(["2.0.0", "2.1.0", "current.json"], Entries(_root.SkillsDir));
    }

    [Fact]
    public void Without_current_json_nothing_is_deleted_and_nothing_is_current()
    {
        Installed("2.0.0");
        Directory.CreateDirectory(_root.SkillsVersionDir("0.0.0+ddb14e8"));

        var repair = Repair();

        Assert.Null(repair.Current);
        Assert.Null(repair.Unusable);
        Assert.Equal(["0.0.0+ddb14e8", "2.0.0"], Entries(_root.SkillsDir));
    }

    [Fact]
    public void An_unreadable_current_json_is_unusable_and_written_again_empty()
    {
        Installed("2.0.0");
        Directory.CreateDirectory(_root.SkillsDir);
        File.WriteAllText(_root.CurrentJsonPath, "{ broken");

        var repair = Repair();

        Assert.Null(repair.Current);
        Assert.Equal("current.json", repair.Unusable?.Version);
        Assert.Equal(CurrentState.Empty.ToString(), CurrentState.Read(_root.CurrentJsonPath)!.ToString());
        Assert.Null(Repair().Current); // a watcher reload or another retry sees the rewritten state
        Assert.True(Directory.Exists(_root.SkillsVersionDir("2.0.0")));
    }

    [Theory]
    [InlineData("missing folder")]
    [InlineData("load failure")]
    [InlineData("another version inside")]
    [InlineData("minKit above the kit")]
    public void An_unusable_current_falls_back_to_a_usable_previous(string how)
    {
        Installed("2.0.0");
        var builder = TestPackageBuilder.Standard(how == "another version inside" ? "2.5.0" : "2.1.0");
        if (how == "minKit above the kit")
            builder.MinKit = "0.2.0";
        if (how != "missing folder")
            builder.WriteFolder(_root.SkillsVersionDir("2.1.0"));
        if (how == "load failure")
            File.WriteAllText(Path.Combine(_root.SkillsVersionDir("2.1.0"), "skills", "sw-macro-database", "gotchas.json"), "{}");
        new CurrentState("2.1.0", "2.0.0", ["1.5.0"]).Write(_root.CurrentJsonPath);

        var repair = Repair();

        Assert.Equal("2.0.0", repair.Current?.Version);
        Assert.Equal("2.1.0", repair.Unusable?.Version);
        Assert.Equal(new CurrentState("2.0.0", null, how == "minKit above the kit" ? ["1.5.0"] : ["1.5.0", "2.1.0"]).ToString(), CurrentState.Read(_root.CurrentJsonPath)!.ToString());
        Assert.Equal(["2.0.0", "current.json"], Entries(_root.SkillsDir));
        Assert.True(_log.Has("knowledge.unusable"));
    }

    [Fact]
    public void An_unusable_current_without_a_usable_previous_leaves_none()
    {
        var builder = TestPackageBuilder.Standard("2.1.0");
        builder.MinKit = "9.0.0";
        Installed("2.1.0", builder);
        new CurrentState("2.1.0", "2.0.0", []).Write(_root.CurrentJsonPath); // previous's folder is gone

        var repair = Repair();

        Assert.Null(repair.Current);
        Assert.Contains("needs SW-Agent with Kit 9.0.0 or later", repair.Unusable?.Reason, StringComparison.Ordinal);
        Assert.Equal(new CurrentState(null, null, []).ToString(), CurrentState.Read(_root.CurrentJsonPath)!.ToString());
    }

    [Fact]
    public void A_loaded_package_that_is_current_is_not_loaded_again()
    {
        Installed("2.0.0");
        new CurrentState("2.0.0", null, []).Write(_root.CurrentJsonPath);
        var loaded = _store.Repair(null).Current!;

        Assert.Same(loaded, _store.Repair(loaded).Current);

        // Another package of the same version put there (by a CLI install beside the bridge): read again.
        var other = TestPackageBuilder.Standard("2.0.0");
        other.BuiltFrom = new string('9', 40);
        Directory.Delete(_root.SkillsVersionDir("2.0.0"), recursive: true);
        Installed("2.0.0", other);
        Assert.NotSame(loaded, _store.Repair(loaded).Current);
    }

    [Fact]
    public void The_index_sweep_keeps_current_previous_and_pending_and_drops_other_hashes_of_the_same_version()
    {
        var current = KnowledgePackage.Load(Installed("2.1.0"));
        var previous = KnowledgePackage.Load(Installed("2.0.0"));
        Pending("2.2.0");
        var pending = KnowledgePackage.Load(_root.PendingVersionDir("2.2.0"));
        new CurrentState("2.1.0", "2.0.0", []).Write(_root.CurrentJsonPath);
        Directory.CreateDirectory(_root.IndexDir);
        var keep = new[] { current, previous, pending }.Select(p => Path.GetFileName(_root.IndexPath(p.Version, p.PackageJsonSha256))).ToList();
        foreach (var name in keep.Concat(["2.1.0-00000000.db", "0.0.0+ddb14e8.db", "1.0.0-12345678.db"]))
            File.WriteAllText(Path.Combine(_root.IndexDir, name), "");

        _store.SweepIndexes(CurrentState.Read(_root.CurrentJsonPath)!);

        Assert.Equal(keep.Order(StringComparer.Ordinal), Entries(_root.IndexDir));
    }

    [Fact]
    public void A_rename_is_retried_and_then_given_up_as_transient()
    {
        var from = Directory.CreateDirectory(Path.Combine(_temp.Path, "from")).FullName;
        var to = Path.Combine(_temp.Path, "to");
        var tries = 0;
        var flaky = new KnowledgeStore(_root, Pin, Kit, _log)
        {
            Pause = TimeSpan.FromMilliseconds(1),
            Move = (a, b) =>
            {
                if (++tries < 4)
                    throw new IOException("held by the indexer");
                Directory.Move(a, b);
            },
        };

        flaky.Rename(from, to, []);

        Assert.Equal(4, tries);
        Assert.True(Directory.Exists(to));
        var never = new KnowledgeStore(_root, Pin, Kit, _log) { Pause = TimeSpan.FromMilliseconds(1), Move = (_, _) => throw new UnauthorizedAccessException("denied") };
        Assert.Throws<KnowledgeTransientException>(() => never.Rename(to, from, []));
        Assert.Equal(3 + (KnowledgeStore.RenameAttempts - 1), _log.Lines.Count(l => l.StartsWith("knowledge.renameRetry ", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_rename_deletes_a_target_in_the_way_unless_it_is_kept()
    {
        var from = Directory.CreateDirectory(Path.Combine(_temp.Path, "from")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_temp.Path, "2.0.0")).FullName;
        File.WriteAllText(Path.Combine(target, "old.txt"), "old");

        Assert.Throws<IOException>(() => _store.Rename(from, target, ["2.0.0"]));
        Assert.True(File.Exists(Path.Combine(target, "old.txt")));

        _store.Rename(from, target, ["2.1.0"]);
        Assert.False(File.Exists(Path.Combine(target, "old.txt")));
    }

    [Fact]
    public void A_failed_pending_replacement_keeps_the_previous_update()
    {
        Installed("2.0.0");
        var state = new CurrentState("2.0.0", null, []);
        state.Write(_root.CurrentJsonPath);
        Pending("2.1.0");
        var staged = TestPackageBuilder.Standard("2.2.0").WriteFolder(Path.Combine(_root.SkillsStagingDir, "2.2.0"));
        var package = KnowledgePackage.Load(staged);
        var oldRelease = PendingRelease.Read(_root.PendingReleasePath("2.1.0"));
        var failing = new KnowledgeStore(_root, Pin, Kit, _log)
        {
            Pause = TimeSpan.Zero,
            Move = (_, _) => throw new IOException("temporarily locked"),
        };

        Assert.Throws<KnowledgeTransientException>(() => failing.MakePending(new VerifiedPackage(staged, package),
            oldRelease with { Version = package.Version, PackageSha256 = package.PackageJsonSha256 }));

        Assert.Equal("2.1.0", _store.PendingVersion());
        Repair();
        Assert.Equal(["2.1.0", "2.1.0.release.json"], Entries(_root.SkillsPendingDir));
    }

    [Fact]
    public void An_install_never_overwrites_a_different_previous_package()
    {
        Installed("2.0.0");
        Installed("2.1.0");
        var state = new CurrentState("2.1.0", "2.0.0", []);
        state.Write(_root.CurrentJsonPath);
        var builder = TestPackageBuilder.Standard("2.0.0");
        builder.BuiltFrom = new string('9', 40);
        var staged = builder.WriteFolder(Path.Combine(_root.SkillsStagingDir, "2.0.0"));
        var installed = Path.Combine(_root.SkillsVersionDir("2.0.0"), "package.json");
        var before = PackageVerifier.Sha256File(installed);

        Assert.Throws<IOException>(() => _store.Install(staged, "2.0.0", state, service: null));

        Assert.Equal(state.ToString(), CurrentState.Read(_root.CurrentJsonPath)!.ToString());
        Assert.Equal(before, PackageVerifier.Sha256File(installed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_crash_after_package_rename_leaves_the_current_intact(bool fromPending)
    {
        Installed("2.0.0");
        var state = new CurrentState("2.0.0", null, []);
        state.Write(_root.CurrentJsonPath);
        var source = fromPending ? _root.PendingVersionDir("2.1.0") : Path.Combine(_root.SkillsStagingDir, "2.1.0");
        var package = KnowledgePackage.Load(TestPackageBuilder.Standard("2.1.0").WriteFolder(source));
        if (fromPending)
        {
            new PendingRelease("2.1.0", new ReleaseInfo("v2.1.0", null, null, []),
                new ReleaseAsset("asset.zip", "uploaded", 1, null, "https://example.invalid/asset.zip"), package.PackageJsonSha256)
                .Write(_root.PendingReleasePath("2.1.0"));
            var approved = _store.ReadPendingPackage("2.1.0", package.PackageJsonSha256);
            Assert.NotNull(approved);
            source = _store.StagePendingInstall(approved);
        }
        var interrupted = new KnowledgeStore(_root, Pin, Kit, _log)
        {
            Move = (from, to) =>
            {
                Directory.Move(from, to);
                throw new InvalidOperationException("simulated process stop");
            },
        };

        Assert.Throws<InvalidOperationException>(() => interrupted.Install(source, "2.1.0", state, service: null));
        Assert.True(Directory.Exists(_root.SkillsVersionDir("2.1.0")));

        var repair = Repair();
        Assert.Equal("2.0.0", repair.Current?.Version);
        Assert.False(Directory.Exists(_root.SkillsVersionDir("2.1.0")));
        if (fromPending)
            Assert.Equal(["2.1.0", "2.1.0.release.json"], Entries(_root.SkillsPendingDir));
        else
            Assert.Empty(Entries(_root.SkillsPendingDir));
    }

    [Theory]
    [InlineData("2.1.0", null, null, null, null)]
    [InlineData("2.0.0", null, null, null, "not newer than the installed 2.0.0")]
    [InlineData("1.9.0", null, null, null, "not newer than the installed 2.0.0")]
    [InlineData("2.0.0-rc.1", null, null, null, "not newer than the installed 2.0.0")]
    [InlineData("2.1.0", "2.1.0", null, null, "skipped (rolled back from, or found unusable)")]
    [InlineData("2.1.0", null, "2.1.0", null, "not newer than 2.1.0, which waits for review")]
    [InlineData("2.1.0", null, "2.2.0", null, "not newer than 2.2.0, which waits for review")]
    [InlineData("2.3.0", null, "2.2.0", null, null)]
    [InlineData("2.1.0", null, null, "0.1.0-test", "refused before by this SW-Agent (bad)")]
    [InlineData("2.1.0", null, null, "0.0.9", null)] // refused by an older bridge: offered again
    public void The_offering_rules(string release, string? skipped, string? pending, string? refusedBy, string? why)
    {
        var state = new CurrentState("2.0.0", null, skipped is null ? [] : [skipped]);
        var refused = refusedBy is null ? null : new RefusedRelease("2.1.0", "bad", refusedBy);
        Assert.Equal(why, KnowledgeUpdater.WhyNotOffered(SemanticVersion.Parse(release), state, pending, refused, "0.1.0-test"));
    }

    [Fact]
    public void The_asset_must_be_one_uploaded_zip_with_a_digest_within_the_size()
    {
        var version = SemanticVersion.Parse("2.1.0");
        var digest = "sha256:" + new string('d', 64);
        ReleaseAsset Asset(string name = "sw-macro-database-2.1.0.zip", string state = "uploaded", long size = 100, string? d = null) => new(name, state, size, d ?? digest, "https://x/a.zip");
        (ReleaseAsset?, string?, string?) Check(params ReleaseAsset[] assets) => KnowledgeUpdater.CheckAsset(new ReleaseInfo("v2.1.0", null, null, assets), version, 1000);

        Assert.Equal(new string('d', 64), Check(Asset(), Asset("notes.txt")).Item2);
        Assert.Equal("the release has no asset sw-macro-database-2.1.0.zip", Check(Asset("sw-macro-database-2.0.0.zip")).Item3);
        Assert.Equal("the release has 2 assets named sw-macro-database-2.1.0.zip", Check(Asset(), Asset()).Item3);
        Assert.Contains("is not uploaded yet", Check(Asset(state: "open")).Item3, StringComparison.Ordinal);
        Assert.Contains("has no sha256 digest", Check(Asset(d: "sha256:" + new string('D', 64))).Item3, StringComparison.Ordinal);
        Assert.Contains("has no sha256 digest", Check(Asset(d: "")).Item3, StringComparison.Ordinal);
        Assert.Contains("more than 1000", Check(Asset(size: 1001)).Item3, StringComparison.Ordinal);
    }

    [Fact]
    public void The_schedule()
    {
        var options = new KnowledgeUpdaterOptions(Pin, Kit, "0.1.0");
        var now = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset Next(DateTimeOffset? last = null, DateTimeOffset? retry = null, bool pinned = false, bool start = false) =>
            KnowledgeUpdater.NextCheck(new UpdateCache(null, last, null, retry, null), pinned, now, start, options);

        Assert.Equal(now.AddMinutes(2), Next(start: true));                            // never checked: 2 minutes after the start
        Assert.Equal(now.AddMinutes(2), Next(now.AddHours(-25), start: true));         // over a day old
        Assert.Equal(now.AddMinutes(2), Next(now.AddHours(1), start: true));           // in the future
        Assert.Equal(now.AddHours(14), Next(now.AddHours(-10), start: true));          // otherwise a day after it
        Assert.Equal(now, Next(now.AddHours(-25)));                                    // due, not at a start: now
        Assert.Equal(now.AddMinutes(30), Next(now.AddHours(-1), now.AddMinutes(30))); // after a transient failure
        Assert.Equal(now, Next(now.AddHours(-1), now.AddMinutes(-5)));                 // its time has passed
        Assert.Equal(now.AddHours(1), Next(null, now.AddDays(3)));                     // a clock set back: at most the retry delay
        Assert.Equal(now, Next(pinned: true));                                         // the pinned install, now
        Assert.Equal(now.AddMinutes(40), Next(null, now.AddMinutes(40), pinned: true)); // after it failed
    }

    [Fact]
    public void The_script_set_comparison()
    {
        var before = TestPackageBuilder.Standard("2.0.0");
        var after = TestPackageBuilder.Standard("2.1.0");
        var a = KnowledgePackage.Load(before.WriteFolder(Path.Combine(_temp.Path, "a")));
        Assert.Empty(ScriptChange.Between(a, KnowledgePackage.Load(after.WriteFolder(Path.Combine(_temp.Path, "same")))));

        after.Scripts[0] = after.Scripts[0] with { Code = "// changed\n" };
        after.Scripts.RemoveAt(1);
        after.Scripts.Add(new TestScript("split-configurations", "Split", "writes-new-files", false, "unverified", "[]", [], "// new\n"));
        var b = KnowledgePackage.Load(after.WriteFolder(Path.Combine(_temp.Path, "b")));

        Assert.Equal(
            [new ScriptChange("convert-step", ScriptChangeKind.Changed), new ScriptChange("split-configurations", ScriptChangeKind.Added), new ScriptChange("upgrade-file-version", ScriptChangeKind.Removed)],
            ScriptChange.Between(a, b));
        Assert.Equal(2, ScriptChange.Between(null, a).Count);
    }

    [Theory]
    [InlineData("skills/sw-macro-database/SKILL.md", null)]
    [InlineData("scripts/convert-step/script.csx", null)]
    [InlineData("a/b c.md", "the segment 'b c.md' is not letters")]
    [InlineData("a/.hidden", "the segment '.hidden' is not letters")]
    [InlineData("a/b.", "ends in '.'")]
    [InlineData("a//b", "the segment '' is not letters")]
    [InlineData("/a", "the segment '' is not letters")]
    [InlineData("a/../b", "the segment '..' is not letters")]
    [InlineData("a\\b", "the segment 'a\\b' is not letters")]
    [InlineData("a/CON", "is a Windows device name")]
    [InlineData("a/nul.txt", "is a Windows device name")]
    [InlineData("a/com1.md", "is a Windows device name")]
    [InlineData("a/é.md", "is not letters")]
    public void The_path_rule(string path, string? problem)
    {
        var found = PackagePath.Problem(path);
        if (problem is null)
            Assert.Null(found);
        else
            Assert.Contains(problem, found, StringComparison.Ordinal);
    }

    [Fact]
    public void The_path_rule_limits_length_and_segments()
    {
        Assert.Null(PackagePath.Problem(string.Join('/', Enumerable.Repeat("a", 12))));
        Assert.Contains("more than 12 segments", PackagePath.Problem(string.Join('/', Enumerable.Repeat("a", 13))), StringComparison.Ordinal);
        Assert.Null(PackagePath.Problem(new string('a', 150)));
        Assert.Contains("longer than 150", PackagePath.Problem(new string('a', 151)), StringComparison.Ordinal);
    }
}
