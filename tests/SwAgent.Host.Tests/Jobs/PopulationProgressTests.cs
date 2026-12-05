#if DEBUG
using System.Text.Json.Nodes;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class PopulationProgressTests
{
    [Fact]
    public void Started_stage_is_readable_during_native_work_and_failure_is_retained()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, PopulationProgress.Leaf);
            using var progress = new PopulationProgress(path);
            var error = Assert.Throws<IOException>(() => progress.Run("measureProtectedParts/afterSave/P.sldprt", () =>
            {
                Assert.Equal("started", (string?)Assert.Single(Read(path))["state"]);
                throw new IOException("fixture measurement interrupted");
            }));

            var complete = Read(path);
            Assert.Equal(["started", "failed"], complete.Select(row => (string?)row["state"]));
            Assert.Equal(error.Message, (string?)complete[1]["detail"]!["error"]);
            Assert.Throws<IOException>(() => new PopulationProgress(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Write_ahead_flush_must_finish_before_mutation_authority_is_checked()
    {
        using var stream = new MemoryStream();
        var holding = true;
        using var progress = new PopulationProgress(stream, () => holding = false);
        var touchedCad = false;

        Assert.Throws<IOException>(() => progress.RunMutation("save", () =>
        {
            if (!holding)
                throw new IOException("input hold released");
        }, () => touchedCad = true));

        Assert.False(touchedCad);
    }

    [Fact]
    public void Terminal_journal_fault_prevents_publish_and_retains_the_failed_stage()
    {
        using var stream = new MemoryStream();
        using var progress = new PopulationProgress(stream, () => throw new IOException("disk fault"));
        var authorizedToPublish = false;

        var error = Assert.Throws<PopulationProgress.JournalException>(() =>
            progress.VerifyAndClose("preparePopulatedSeededAssembly", () => authorizedToPublish = true));

        Assert.False(authorizedToPublish);
        Assert.Equal("preparePopulatedSeededAssembly", error.Stage);
        Assert.Same(error, progress.Fault);
    }

    private static JsonNode[] Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!).ToArray();
    }
}
#endif
