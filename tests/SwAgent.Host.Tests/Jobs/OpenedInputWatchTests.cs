using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// The watch of a part a live assembly edit opens itself, on real files. SolidWorks' open is stood in for by an open that shares
/// nothing, which breaks an observation as SolidWorks' read-only OpenDoc6 does.
/// </summary>
public sealed class OpenedInputWatchTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("sw-agent-opened-input-");
    private readonly List<JobFinding> _findings = [];

    private string Part => Path.Combine(_folder.FullName, "input.sldprt");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void Our_own_open_is_not_a_change()
    {
        using var watch = Armed();

        watch.BeforeOpen(Part, _findings.Add);
        SolidWorksOpens();
        watch.AfterOpen(Part, _findings.Add, CancellationToken.None);

        watch.Verify(_findings.Add);
        watch.Close(Part, _findings.Add);
        Assert.Empty(_findings);
    }

    [Fact]
    public void A_change_before_the_open_is_refused()
    {
        using var watch = Armed();

        File.WriteAllText(Part, "someone else's");

        Assert.ThrowsAny<IOException>(() => watch.BeforeOpen(Part, _findings.Add));
        Assert.NotEmpty(_findings);
    }

    [Theory]
    [InlineData("other-bytes")]
    [InlineData("same-bytes")]
    [InlineData("replaced")]
    [InlineData("time-only")]
    public void A_change_during_the_open_is_refused(string change)
    {
        using var watch = Armed();
        watch.BeforeOpen(Part, _findings.Add);

        SolidWorksOpens();
        Change(change);

        Assert.Throws<LiveEditDiskVerification.ChangedException>(() => watch.AfterOpen(Part, _findings.Add, CancellationToken.None));
        Assert.Equal("protectedFileChanged", Assert.Single(_findings).Kind);
    }

    [Theory]
    [InlineData("other-bytes")]
    [InlineData("same-bytes")]
    [InlineData("replaced")]
    public void A_change_after_the_open_is_refused(string change)
    {
        using var watch = Armed();
        watch.BeforeOpen(Part, _findings.Add);
        SolidWorksOpens();
        watch.AfterOpen(Part, _findings.Add, CancellationToken.None);

        Change(change);

        Assert.ThrowsAny<IOException>(() => watch.Verify(_findings.Add));
    }

    [Theory]
    [InlineData("same-bytes")]
    [InlineData("time-only")]
    public void A_write_after_the_watch_ended_still_shows_in_the_time(string change)
    {
        using var watch = Armed();
        watch.BeforeOpen(Part, _findings.Add);
        SolidWorksOpens();
        watch.AfterOpen(Part, _findings.Add, CancellationToken.None);
        watch.Close(Part, _findings.Add);
        watch.Verify(_findings.Add);

        Change(change);

        Assert.Throws<LiveEditDiskVerification.ChangedException>(() => watch.Verify(_findings.Add));
    }

    private OpenedInputWatch Armed()
    {
        File.WriteAllText(Part, "saved part");
        // A second ago, so that a write during the test has another modification time.
        File.SetLastWriteTimeUtc(Part, DateTime.UtcNow.AddSeconds(-5));
        return OpenedInputWatch.Arm([new(Part, LivePartWritePreflight.ReadFile(Part))], CancellationToken.None);
    }

    private void SolidWorksOpens() => new FileStream(Part, FileMode.Open, FileAccess.Read, FileShare.None).Dispose();

    private void Change(string change)
    {
        switch (change)
        {
            case "other-bytes":
                File.WriteAllText(Part, "saved parT");
                break;
            case "same-bytes":
                File.WriteAllText(Part, "saved part");
                break;
            case "replaced":
                var time = File.GetLastWriteTimeUtc(Part);
                var other = Part + ".new";
                File.WriteAllText(other, "saved part");
                File.SetLastWriteTimeUtc(other, time);
                File.Move(other, Part, overwrite: true);
                break;
            default:
                File.SetLastWriteTimeUtc(Part, DateTime.UtcNow);
                break;
        }
    }
}
