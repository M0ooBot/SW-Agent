using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

/// <summary>MCP progress for a followed job (SPEC/02 §10.6) on a fake clock: stage changes, worker lines, a keep-alive every 15 s while nothing else was sent.</summary>
public sealed class JobProgressTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 19, 10, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = new(Start);
    private readonly Sink _sink = new();

    private static Job NewJob() => new(JobId.New(), new JobRequest("s1", "sw_query", JobKind.Query, JsonDocument.Parse("{}").RootElement.Clone(), CallerInfo.Windows, new JobDeadlines(30_000, 600_000), JobResultReader.Client), Start);

    private Task Sent(int count) => FakeWorkers.Until(() => _sink.Sent.Count >= count, TimeSpan.FromSeconds(5), $"{count} progress notifications");

    [Fact]
    public async Task The_current_stage_goes_at_once_then_each_stage_and_line_with_a_rising_counter()
    {
        var job = NewJob();
        await using (new JobProgress(job, _sink, _time))
        {
            await Sent(1);
            job.MarkDispatched(Start);
            job.AddProgressLine("waiting for the open to finish");
            job.EnterPhase(JobPhase.Serialising, Start);
            await Sent(4);
        }
        Assert.Equal([(1, "queued"), (2, "running"), (3, "waiting for the open to finish"), (4, "serialising")], _sink.Sent);
    }

    [Fact]
    public async Task A_keep_alive_goes_every_fifteen_seconds_while_nothing_else_was_sent()
    {
        var job = NewJob();
        job.MarkDispatched(Start);
        await using (new JobProgress(job, _sink, _time))
        {
            await Sent(1);
            _time.Advance(TimeSpan.FromSeconds(14));
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Single(_sink.Sent);
            _time.Advance(TimeSpan.FromSeconds(1));
            await Sent(2);
            Assert.Equal((2, "running"), _sink.Sent.Last());

            _time.Advance(TimeSpan.FromSeconds(10));
            job.AddProgressLine("a line"); // the next keep-alive counts from this one
            await Sent(3);
            _time.Advance(TimeSpan.FromSeconds(10));
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.Equal(3, _sink.Sent.Count);
            _time.Advance(TimeSpan.FromSeconds(5));
            await Sent(4);
        }
        _time.Advance(TimeSpan.FromMinutes(1));
        job.AddProgressLine("after the call returned");
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(4, _sink.Sent.Count); // none once the call has returned
    }

    [Fact]
    public async Task A_finished_job_sends_nothing_and_a_client_that_fails_does_not_break_the_call()
    {
        var done = NewJob();
        done.Complete(SwAgent.Bridge.Tools.ToolResult.Success("ok"), null, Start);
        await using (new JobProgress(done, _sink, _time))
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Empty(_sink.Sent);

        var job = NewJob();
        var failing = new Sink { Fail = true };
        await using (new JobProgress(job, failing, _time))
        {
            job.MarkDispatched(Start);
            await FakeWorkers.Until(() => failing.Attempts >= 2, TimeSpan.FromSeconds(5), "two attempts");
        }
    }

    private sealed class Sink : IProgressSink
    {
        private int _attempts;

        public ConcurrentQueue<(int, string)> Sent { get; } = new();

        public bool Fail { get; init; }

        public int Attempts => _attempts;

        public Task SendAsync(int progress, string message)
        {
            Interlocked.Increment(ref _attempts);
            if (Fail)
                throw new IOException("fake: the client went away");
            Sent.Enqueue((progress, message));
            return Task.CompletedTask;
        }
    }
}
