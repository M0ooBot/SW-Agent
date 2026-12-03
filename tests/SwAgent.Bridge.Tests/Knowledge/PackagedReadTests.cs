using System.Collections.Concurrent;
using System.Text.Json;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Tests.Shared;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Knowledge;

public sealed class PackagedReadTests : IDisposable
{
    private const string ReadId = "inspect-part";
    private static readonly KnowledgePin Pin = KnowledgePin.Parse("v2.0.0 sha256:" + new string('a', 64));
    private static readonly SemanticVersion Kit = SemanticVersion.Parse("0.2.0");
    private readonly TempFolder _folder = new();
    private readonly DataRoot _root;
    private readonly KnowledgeStore _store;
    private readonly KnowledgeService _service;
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public PackagedReadTests()
    {
        _root = new DataRoot(_folder.Path);
        _store = new KnowledgeStore(_root, Pin, Kit, new MemoryLog());
        _service = new KnowledgeService(_root, null);
    }

    [Theory]
    [InlineData("script.json")]
    [InlineData("script.csx")]
    public void Installed_script_bytes_must_match_the_verified_manifest(string name)
    {
        var state = Install("2.0.1", 1, CurrentState.Empty);
        var pinned = CurrentState.Read(_root.CurrentJsonPath)!;
        Assert.Equal(state.CurrentManifestSha256, pinned.CurrentManifestSha256);
        var args = Json("""{"part":"doc:Test"}""");
        Assert.Null(Resolve(args).Error);
        var path = Path.Combine(_root.SkillsVersionDir("2.0.1"), "scripts", ReadId, name);
        var bytes = File.ReadAllBytes(path);
        bytes[^1] = (byte)' ';
        File.WriteAllBytes(path, bytes);
        var error = Resolve(args).Error!;
        Assert.Contains("preflight_failed", error.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("no longer matches", error.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Repair_does_not_adopt_a_rewritten_installed_manifest()
    {
        var older = Install("2.0.1", 1, CurrentState.Empty);
        Install("2.0.2", 2, older);
        var installed = Path.Combine(_root.SkillsVersionDir("2.0.2"), "package.json");
        File.AppendAllText(installed, "\n");
        var repair = _store.Repair(null);
        Assert.Equal("2.0.1", repair.State.Current);
        Assert.Equal(older.CurrentManifestSha256, repair.State.CurrentManifestSha256);
        Assert.Equal("2.0.2", repair.Unusable?.Version);
    }

    [Fact]
    public async Task Resolving_while_rollback_swaps_the_active_package_never_mixes_source_and_metadata()
    {
        var state = Install("2.0.1", 1, CurrentState.Empty);
        state = Install("2.0.2", 2, state);
        var args = Json("""{"part":"doc:Test","folder":"/mnt/c/Work","extra":["/home/me/input.txt"]}""");
        var caller = CallerInfo.Wsl("Ubuntu");
        var before = _service.ResolveScript(ReadId, args, true, caller);
        var versions = new ConcurrentBag<string>();
        var observations = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                var resolution = _service.ResolveScript(ReadId, args, true, caller);
                var request = Parse(resolution, caller);
                var revision = Assert.IsType<int>(request.Parameters["revision"]);
                Assert.InRange(revision, 1, 2);
                Assert.Equal($"ctx.SetResult({revision});\n", request.Code);
                Assert.Equal($"2.0.{revision}", request.PackageVersion);
                Assert.Equal("part", request.TargetParameter);
                Assert.True(request.SingleTarget);
                Assert.True(request.DryRun);
                Assert.Equal(@"C:\Work", request.Parameters["folder"]);
                var paths = Assert.IsAssignableFrom<IReadOnlyList<string>>(request.Parameters["extra"]);
                Assert.Equal(@"\\wsl.localhost\Ubuntu\home\me\input.txt", Assert.Single(paths));
                versions.Add(request.PackageVersion!);
            }
        }, Cancel)));

        for (var i = 0; i < 9; i++)
            (state, _) = _store.Rollback(state, _service);
        await observations;
        Assert.Equal(160, versions.Count);
        Assert.Equal("2.0.2", Parse(before, caller).PackageVersion);
        Assert.Equal("2.0.1", Parse(_service.ResolveScript(ReadId, args, false, caller), caller).PackageVersion);
    }

    [Fact]
    public void Role_free_metadata_stays_visible_and_is_refused_for_execution()
    {
        var builder = TestPackageBuilder.Standard("2.0.1");
        builder.Scripts.Add(new TestScript(ReadId, "Inspect", "read-only", false, "unverified", "[]", [], "ctx.SetResult(1);\n"));
        VerifyAndInstall(builder, "2.0.1", CurrentState.Empty);
        Assert.Contains(ReadId, _service.ScriptsList().ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("explicit model", Resolve(Json("{}")).Error!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_replaced_download_cannot_supply_the_manifest_receipt()
    {
        const string version = "2.0.1";
        var zip = Path.Combine(_folder.Path, "candidate.zip");
        var original = TestPackageBuilder.Standard(version).WriteZip(zip);
        var replacement = TestPackageBuilder.Standard(version);
        replacement.Scripts.Clear();
        replacement.WriteZip(zip);

        var refusal = Assert.Throws<KnowledgeRefusedException>(() => PackageVerifier.Verify(
            _root, zip, SemanticVersion.Parse(version), Kit, VerifierLimits.Default, original));
        Assert.Contains("download digest", refusal.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_root.SkillsStagingDir));
    }

    [Fact]
    public void A_staging_manifest_that_changed_after_archive_verification_is_refused()
    {
        const string version = "2.0.1";
        var verified = Verify(TestPackageBuilder.Standard(version), version);
        var manifest = Path.Combine(verified.Folder, "package.json");
        // Whitespace keeps the manifest valid JSON and leaves all constituent hashes correct.
        File.AppendAllText(manifest, "\n");
        var ex = Assert.Throws<KnowledgeRefusedException>(() => PackageVerifier.CheckFolder(
            _root, verified.Folder, SemanticVersion.Parse(version), Kit, verified.Package.PackageJsonSha256));
        Assert.Contains("package.json is not the one expected", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Oversized_installed_manifest_and_package_content_are_unusable_during_repair()
    {
        var older = Install("2.0.1", 1, CurrentState.Empty);
        Install("2.0.2", 2, older);
        var installed = _root.SkillsVersionDir("2.0.2");
        var manifest = Path.Combine(installed, "package.json");
        var bytes = File.ReadAllBytes(manifest);
        var installedState = CurrentState.Read(_root.CurrentJsonPath)!;

        Expand(manifest, KnowledgeFiles.MaxJsonBytes + 1L);
        var repair = _store.Repair(null);
        Assert.Equal("2.0.1", repair.State.Current);
        Assert.Contains("limit", repair.Unusable?.Reason, StringComparison.Ordinal);

        File.WriteAllBytes(manifest, bytes);
        installedState.Write(_root.CurrentJsonPath);
        var search = Path.Combine(installed, KnowledgePackage.SkillFolder, "search.sql");
        Expand(search, VerifierLimits.Default.MaxExtractedBytes + 1);
        repair = _store.Repair(null);
        Assert.Equal("2.0.1", repair.State.Current);
        Assert.Contains("limit", repair.Unusable?.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Oversized_pointer_and_pending_receipt_have_bounded_recovery()
    {
        var state = Install("2.0.1", 1, CurrentState.Empty);
        const string pendingVersion = "2.0.2";
        var package = Verify(TestPackageBuilder.Standard(pendingVersion), pendingVersion);
        var digest = package.Package.PackageJsonSha256;
        var asset = new ReleaseAsset("asset.zip", "uploaded", 1, null, "https://example.invalid/asset.zip");
        _store.MakePending(package, new PendingRelease(pendingVersion, new ReleaseInfo("v" + pendingVersion, null, null, []), asset, digest));
        Expand(_root.PendingReleasePath(pendingVersion), KnowledgeFiles.MaxJsonBytes + 1L);
        Assert.Null(_store.ReadPendingPackage(pendingVersion, digest));
        Assert.False(Directory.Exists(_root.PendingVersionDir(pendingVersion)));

        Expand(_root.CurrentJsonPath, KnowledgeFiles.MaxJsonBytes + 1L);
        var repair = _store.Repair(null);
        Assert.False(repair.HasKnownState);
        Assert.Contains("limit", repair.Unusable?.Reason, StringComparison.Ordinal);
        Assert.True(Directory.Exists(_root.SkillsVersionDir(state.Current!)));
    }

    private static void Expand(string path, long size)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
        file.SetLength(size);
    }

    private CurrentState Install(string version, int revision, CurrentState state)
    {
        var builder = TestPackageBuilder.Standard(version);
        var declarations = """
            [
              {"name": "part", "type": "file", "role": "targets", "required": true, "description": "Read target."},
              {"name": "revision", "type": "int", "required": false, "description": "Fixture revision.", "default": REVISION},
              {"name": "folder", "type": "folder", "required": false, "description": "Input directory."},
              {"name": "extra", "type": "files", "required": false, "description": "Additional paths."}
            ]
            """.Replace("REVISION", revision.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        builder.Scripts.Add(new TestScript(ReadId, "Inspect", "read-only", false, "unverified", declarations, [],
            $"ctx.SetResult({revision});\n") { OpenTargets = true });
        return VerifyAndInstall(builder, version, state);
    }

    private CurrentState VerifyAndInstall(TestPackageBuilder builder, string version, CurrentState state)
    {
        var verified = Verify(builder, version);
        return _store.Install(verified.Folder, version, state, _service, verified.Package.PackageJsonSha256).State;
    }

    private VerifiedPackage Verify(TestPackageBuilder builder, string version)
    {
        var zip = Path.Combine(_folder.Path, version + ".zip");
        builder.WriteZip(zip);
        return PackageVerifier.Verify(_root, zip, null, Kit, VerifierLimits.Default);
    }

    private static VerifiedScriptRequest Parse(PackagedScriptResolution resolution, CallerInfo caller)
    {
        Assert.True(resolution.Error is null, resolution.Error?.ToJsonString());
        return VerifiedScriptRequest.Parse(resolution.Payload, caller);
    }

    private PackagedScriptResolution Resolve(JsonElement parameters) => _service.ResolveScript(ReadId, parameters, false, CallerInfo.Windows);

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public void Dispose()
    {
        _service.Dispose();
        _folder.Dispose();
    }
}
