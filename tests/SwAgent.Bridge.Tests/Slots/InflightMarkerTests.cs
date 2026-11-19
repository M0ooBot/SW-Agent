using System.Text.Json;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using Xunit;

namespace SwAgent.Bridge.Tests.Slots;

/// <summary>The in-flight marker (SPEC/02 §4.1): written, deleted, and read at start.</summary>
public sealed class InflightMarkerTests : IDisposable
{
    private static readonly DateTimeOffset Started = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();
    private readonly MemoryLog _log = new();

    private InflightMarker Marker => new(new DataRoot(_temp.Path).InflightPath(SlotId.User), _log);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void It_records_the_job_and_the_solidworks_and_is_deleted()
    {
        var job = JobId.New();
        Marker.Write(job, new InstanceRef(4242, Started), Started.AddMinutes(1));

        using (var json = JsonDocument.Parse(File.ReadAllBytes(Marker.Path)))
        {
            Assert.Equal(job.Value, json.RootElement.GetProperty("jobId").GetString());
            Assert.Equal(4242, json.RootElement.GetProperty("swPid").GetInt32());
            Assert.Equal(Started, json.RootElement.GetProperty("swStart").GetDateTimeOffset());
            Assert.Equal(Started.AddMinutes(1), json.RootElement.GetProperty("at").GetDateTimeOffset());
        }
        Marker.Delete();
        Assert.False(File.Exists(Marker.Path));
        Marker.Delete(); // nothing there: no error
    }

    [Fact]
    public void With_no_inflight_folder_there_is_nothing_to_delete_and_nothing_is_logged()
    {
        Assert.False(Directory.Exists(Path.GetDirectoryName(Marker.Path)));
        Marker.Delete(); // each ready on a fresh data root does this
        Assert.Empty(_log.Lines);
    }

    [Fact]
    public void At_start_a_marker_whose_solidworks_runs_makes_the_first_worker_recover_and_goes()
    {
        Marker.Write(JobId.New(), new InstanceRef(4242, Started), Started);

        var recover = Marker.TakeAtStart((pid, start) => pid == 4242 && start == Started);

        Assert.Equal((4242, Started), recover);
        Assert.False(File.Exists(Marker.Path));
        Assert.True(_log.Has("inflight.found"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public void At_start_a_marker_whose_solidworks_is_gone_is_ignored_and_one_that_cannot_be_told_counts(bool? running)
    {
        Marker.Write(JobId.New(), new InstanceRef(4242, Started), Started);

        var recover = Marker.TakeAtStart((_, _) => running);

        Assert.Equal(running is null ? (4242, Started) : null, recover);
        Assert.False(File.Exists(Marker.Path));
    }

    [Fact]
    public void A_damaged_marker_is_ignored_and_deleted()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Marker.Path)!);
        File.WriteAllText(Marker.Path, "{\"swPid\": \"x\"}");

        Assert.Null(Marker.TakeAtStart((_, _) => true));
        Assert.False(File.Exists(Marker.Path));
        Assert.True(_log.Has("inflight.unreadable"));
    }
}
