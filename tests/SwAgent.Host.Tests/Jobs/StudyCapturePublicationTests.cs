using System.ComponentModel;
using System.Text.Json;
using SwAgent.Host.Jobs;
using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class StudyCapturePublicationTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("swagent-capture-publication-");
    private const string Leaf = StudyCapturePublication.ManifestName;
    private static readonly string[] NativeFileNames = ["assembly.SLDASM", "child.SLDPRT", "sibling.SLDPRT"];

    [Fact]
    public void Restart_requires_the_final_receipt_and_preserves_an_interrupted_stage()
    {
        using var run = Create("run");
        using var staging = Create("staging");
        var manifest = Manifest(run);
        Assert.Throws<IOException>(() => StudyCapturePublication.Commit(staging, run, manifest,
            () => throw new IOException("Source verification interrupted.")));

        using var reopened = Pin(run.Path);
        Assert.Null(reopened.Find(Leaf));
        Assert.Throws<Win32Exception>(() => Read(reopened));
        Assert.Equal(manifest, File.ReadAllBytes(Path.Combine(staging.Path, Leaf)));
    }

    [Fact]
    public void Restart_reads_the_same_committed_receipt_and_refuses_tampered_or_partial_bytes()
    {
        using var run = Create("run");
        using var staging = Create("staging");
        var hash = StudyCapturePublication.Commit(staging, run, Manifest(run), () => { });
        using var reopened = Pin(run.Path);
        Assert.True(Read(reopened, hash).GetProperty("verified").GetBoolean());
        Assert.Null(staging.Find(Leaf));

        var destination = Path.Combine(run.Path, Leaf);
        File.AppendAllText(destination, " ");
        Assert.Throws<IOException>(() => Read(reopened, hash));
        File.WriteAllText(destination, """{"verified":true""");
        Assert.Throws<IOException>(() => Read(reopened));
        Assert.Equal("""{"verified":true""", File.ReadAllText(destination));
        File.WriteAllBytes(destination, new byte[StudyCapturePublication.MaxManifestBytes + 1]);
        Assert.Throws<IOException>(() => Read(reopened));
    }

    [Fact]
    public void A_later_target_claim_is_preserved_without_promoting_the_staged_receipt()
    {
        using var run = Create("run");
        using var staging = Create("staging");
        var destination = Path.Combine(run.Path, Leaf);
        Assert.Throws<Win32Exception>(() => StudyCapturePublication.Commit(staging, run, Manifest(run),
            () => File.WriteAllText(destination, "later claimant")));
        Assert.Throws<IOException>(() => Read(run));
        Assert.Equal("later claimant", File.ReadAllText(destination));
        Assert.NotNull(staging.Find(Leaf));
    }

    [Fact]
    public void An_identical_receipt_in_a_reused_run_path_does_not_reestablish_ownership()
    {
        using var staging = Create("staging");
        var runPath = Path.Combine(_fixture.FullName, "run");
        string hash;
        using (var run = Create("run"))
            hash = StudyCapturePublication.Commit(staging, run, Manifest(run), () => { });

        var original = Path.Combine(_fixture.FullName, "displaced");
        Directory.Move(runPath, original);
        using var replacement = Create("run");
        var later = Path.Combine(replacement.Path, Leaf);
        File.Copy(Path.Combine(original, Leaf), later);
        Assert.Throws<IOException>(() => Read(replacement, hash));
        Assert.True(File.Exists(later));
        Assert.True(File.Exists(Path.Combine(original, Leaf)));
    }

    private OutputDirectory Create(string name) => Pin(_fixture.CreateSubdirectory(name).FullName);

    private static OutputDirectory Pin(string path) => OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));

    private static byte[] Manifest(OutputDirectory run) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        verified = true,
        capturePublished = true,
        runFolder = run.Path,
        runFolderIdentity = run.Identity,
        manifest = Path.Combine(run.Path, Leaf),
        capturedFiles = NativeFileNames.Select((name, index) => new
        {
            path = Path.Combine(run.Path, name),
            state = new
            {
                Identity = new FileObjectIdentity(run.Identity.Volume, (ulong)index + 1, 0),
                Length = 1,
                Sha256 = new string('a', 64),
            },
        }),
    });

    private static JsonElement Read(OutputDirectory run, string? hash = null)
    {
        using var receipt = run.OpenForBackup(Leaf, StudyCapturePublication.MaxManifestBytes);
        return StudyCapturePublication.ReadCommitted(run, receipt, hash);
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
