#if DEBUG
using System.Text.Json.Nodes;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class PopulationProgressTests
{
    [Fact]
    public void Assembly_graph_evidence_retains_the_complete_mate_and_exact_dimension_bits()
    {
        using var stream = new MemoryStream();
        int flushes = 0;
        using var progress = new PopulationProgress(stream, () => flushes++);
        const string definition = """{"Distance":0.005,"FlipDimension":false,"MateAlignment":2}""";
        var distance = new AssemblyMate("persistent mate", "Distance1", "MateDistanceDim", false, 0, false, [0.005],
            [new("P-1", "point", 25, "component-origin:origin"), new("Layout-1", "plane", 4, "component-plane:plane")],
            NativeType: 5, Alignment: 2, Flipped: false, FirstArcCondition: 0, SecondArcCondition: 1, Definition: definition);
        var graph = new AgentAssemblySnapshot("Default", [], [distance], []);

        progress.RecordGraph("afterTopOnlyRebuild", "U2Drive.sldasm", graph);
        var row = JsonNode.Parse(stream.ToArray())!;
        var detail = row["detail"]!;

        Assert.Equal(1, flushes);
        Assert.Equal("assemblyGraph/afterTopOnlyRebuild", (string?)row["stage"]);
        Assert.Equal(graph.Fingerprint(), (string?)detail["fingerprint"]);
        var recordedMate = detail["graph"]!["mates"]![0]!;
        Assert.Equal(definition, (string?)recordedMate["definition"]);
        Assert.Equal("plane", (string?)recordedMate["endpoints"]![1]!["entity"]);
        Assert.Equal(1, (int?)recordedMate["secondArcCondition"]);
        Assert.Equal(0.005, (double?)recordedMate["dimensions"]![0]);
        Assert.Equal("3F747AE147AE147B", (string?)detail["mateParameterBits"]![0]!["dimensionBits"]![0]);
        Assert.Equal("3F747AE147AE147B", (string?)detail["mateParameterBits"]![0]!["definitionBits"]!["Distance"]);
    }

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

    [Fact]
    public void Working_directory_setter_is_skipped_if_drift_or_authority_loss_prevents_verification()
    {
        var setCalls = 0;
        for (var failOnCheck = 1; failOnCheck <= 2; failOnCheck++)
        {
            var checks = 0;
            Assert.Throws<IOException>(() => SeededAssemblyFixture.RestoreVerifiedWorkingDirectory(
                "original", () => "changed", _ => { setCalls++; return true; }, () =>
                {
                    if (++checks == failOnCheck)
                        throw new IOException("part drift or authority lost");
                }));
        }
        Assert.Equal(0, setCalls);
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
