using System.Text;
using System.Text.Json;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Timing;
using Xunit;

namespace SwAgent.Core.Tests;

public sealed class JobMeasurementsTests
{
    [Fact]
    public void A_nested_phase_takes_its_time_out_of_the_one_around_it()
    {
        using var job = JobMeasurements.Start();
        var started = System.Diagnostics.Stopwatch.StartNew();
        using (JobMeasurements.Phase("snippet"))
        {
            Thread.Sleep(30);
            using (JobMeasurements.Phase("save"))
                Thread.Sleep(60);
            using (JobMeasurements.PhaseUnlessInPhase("snapshot"))
                Thread.Sleep(20);
        }
        using (JobMeasurements.PhaseUnlessInPhase("snapshot"))
            Thread.Sleep(10);
        var elapsed = started.ElapsedMilliseconds;

        var phases = job.Phases();

        Assert.Equal(["snippet", "save", "snapshot"], phases.Select(phase => phase.Name));
        Assert.InRange(phases[0].Ms, 45, elapsed - 65);
        Assert.InRange(phases[1].Ms, 55, elapsed - 55);
        Assert.InRange(phases.Sum(phase => phase.Ms), 110, elapsed);
    }

    [Fact]
    public void The_script_sits_between_its_own_regions_and_keeps_Kit_work_apart()
    {
        using var job = JobMeasurements.Start();
        JobMeasurements.Region(JobMeasurements.BeforeSnippet);
        using (JobMeasurements.Phase("snapshot"))
            Thread.Sleep(1);
        using (JobMeasurements.Snippet())
        {
            ScriptCallProbe.EnterKit();
            using (JobMeasurements.Phase("save"))
                Thread.Sleep(1);
            ScriptCallProbe.ExitKit("Kit.Docs.SaveOpenPart");
        }
        using (JobMeasurements.Phase("recheck"))
            Thread.Sleep(1);
        JobMeasurements.Region(null);
        using (JobMeasurements.Phase("report"))
            Thread.Sleep(1);

        Assert.Equal(["beforeSnippet", "beforeSnippet/snapshot", "snippet", "snippet/kit", "snippet/save", "afterSnippet",
            "afterSnippet/recheck", "report"], job.Phases().Select(phase => phase.Name));
        Assert.Equal("Kit.Docs.SaveOpenPart", Assert.Single(job.Calls()).Member);
    }

    [Fact]
    public void A_script_outside_an_act_leaves_no_region_behind()
    {
        using var job = JobMeasurements.Start();
        using (JobMeasurements.Snippet())
            Thread.Sleep(1);
        using (JobMeasurements.Phase("report"))
            Thread.Sleep(1);

        Assert.Equal(["snippet", "report"], job.Phases().Select(phase => phase.Name));
    }

    [Fact]
    public void The_first_count_of_open_documents_stays()
    {
        using var job = JobMeasurements.Start();
        Assert.Null(job.OpenDocuments);
        JobMeasurements.SetOpenDocuments(3);
        JobMeasurements.SetOpenDocuments(4);

        Assert.Equal(3, job.OpenDocuments);
    }

    [Fact]
    public void Nothing_is_recorded_without_a_job_and_a_route_keeps_its_first_name()
    {
        using (JobMeasurements.Phase("backup"))
            ScriptCallProbe.Exit("IModelDoc2.GetTitle");
        JobMeasurements.SetRoute("nowhere");

        using var job = JobMeasurements.Start();
        Assert.Null(job.Route);
        JobMeasurements.SetRoute("agent-v1/LiveEdit");
        JobMeasurements.SetRoute("agent_write_act");

        Assert.Equal("agent-v1/LiveEdit", job.Route);
        Assert.Empty(job.Phases());
        Assert.Empty(job.Calls());
    }

    [Fact]
    public void Members_past_the_top_ten_are_summed()
    {
        using var job = JobMeasurements.Start();
        for (var member = 0; member < 13; member++)
        {
            ScriptCallProbe.Enter();
            ScriptCallProbe.Exit("T.M" + member);
        }

        var calls = job.Calls();

        Assert.Equal(JobMeasurements.TopMembers + 1, calls.Count);
        Assert.Equal((JobMeasurements.OtherMembers, 3L), (calls[^1].Member, calls[^1].Count));
    }

    [Fact]
    public void The_new_timing_fields_travel_and_an_older_or_newer_side_still_reads_the_result()
    {
        var job = JobId.New();
        var timing = new JobTiming(1, 2, 3, 10)
        {
            Route = "unrestricted", Phases = [new("snippet", 4)], Calls = [new("ISldWorks.OpenDoc6", 2, 3)],
        };
        var bytes = IpcSerializer.Serialize(ResultMessage.Success(job, JsonSerializer.SerializeToElement(1), timing));

        var read = Assert.IsType<ResultMessage>(IpcSerializer.Deserialize(bytes)).Timing;
        Assert.Equal("unrestricted", read.Route);
        Assert.Equal(timing.Phases, read.Phases);
        Assert.Equal(timing.Calls, read.Calls);

        // An older worker sends none of them; an older bridge ignores fields it does not know.
        var old = IpcSerializer.Serialize(ResultMessage.Success(job, JsonSerializer.SerializeToElement(1), new JobTiming(1, 2, 3, 10)));
        Assert.DoesNotContain("phases", Encoding.UTF8.GetString(old), StringComparison.Ordinal);
        Assert.Null(Assert.IsType<ResultMessage>(IpcSerializer.Deserialize(old)).Timing.Phases);
        var newer = Encoding.UTF8.GetString(old).Replace("\"compileMs\"", "\"somethingNew\":[1],\"compileMs\"", StringComparison.Ordinal);
        Assert.Equal(1, Assert.IsType<ResultMessage>(IpcSerializer.Deserialize(Encoding.UTF8.GetBytes(newer))).Timing.CompileMs);
    }
}
