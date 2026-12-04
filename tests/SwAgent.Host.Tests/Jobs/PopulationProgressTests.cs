#if DEBUG
using System.Text.Json.Nodes;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class PopulationProgressTests
{
    [Fact]
    public void Raw_observation_is_readable_before_native_action_finishes_and_is_retained_on_failure()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, PopulationProgress.Leaf);
            using var progress = new PopulationProgress(path);
            var error = Assert.Throws<IOException>(() => progress.Run("measureProtectedParts/afterSave/P.sldprt", () =>
            {
                progress.Record("measureProtectedParts/afterSave/P.sldprt", "rawRange",
                    SeededAssemblyFixture.RawRangeEvidence(new("Tooth Space Sketch", 1, 2, 3, "equation",
                        0x7FF8000000000001, unchecked((long)0x8000000000000000))));
                var current = Read(path);
                Assert.Equal(["started", "rawRange"], current.Select(row => (string?)row["state"]));
                Assert.Equal("7FF8000000000001", (string?)current[1]["detail"]!["startBits"]);
                Assert.Equal("8000000000000000", (string?)current[1]["detail"]!["endBits"]);
                throw new IOException("fixture measurement interrupted");
            }));

            var complete = Read(path);
            Assert.Equal(["started", "rawRange", "failed"], complete.Select(row => (string?)row["state"]));
            Assert.Equal(error.Message, (string?)complete[2]["detail"]!["error"]);
            Assert.Throws<IOException>(() => new PopulationProgress(path));
        }
        finally { directory.Delete(recursive: true); }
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
