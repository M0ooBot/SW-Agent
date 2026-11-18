using System.Diagnostics;
using System.Globalization;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Timing;
using SwAgent.Bridge.Tools;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

/// <summary>The dispatcher's timings (SPEC/01 §5.3); tests shorten them.</summary>
/// <param name="InlineWindow">How long a SolidWorks call waits for its job before answering <c>pending</c>.</param>
internal sealed record DispatcherOptions(TimeSpan InlineWindow)
{
    /// <summary>The spec's 20 s.</summary>
    public static DispatcherOptions Default { get; } = new(TimeSpan.FromSeconds(20));

    /// <summary>The longest <c>sw_change</c> wait honoured (finished jobs are kept an hour).</summary>
    public static TimeSpan MaxChangeWait { get; } = TimeSpan.FromHours(1);
}

/// <summary>What the dispatcher needs.</summary>
/// <param name="Catalog">The tool definitions.</param>
/// <param name="Scheduler">The job queue.</param>
/// <param name="Worker">What the supervisor knows (for <c>sw_status</c>).</param>
/// <param name="Knowledge">The knowledge tools.</param>
/// <param name="KitHelp">The Kit reference.</param>
/// <param name="Cut">The result cap.</param>
/// <param name="Timing">The timing log; null in tests that do not check it.</param>
/// <param name="Versions">The versions <c>sw_status</c> reports.</param>
/// <param name="Drives">Mapped-drive answers for rendering paths for WSL callers.</param>
/// <param name="Log">The bridge log.</param>
/// <param name="Options">The timings.</param>
internal sealed record DispatcherServices(
    ToolCatalog Catalog,
    JobScheduler Scheduler,
    Func<SupervisorSnapshot> Worker,
    KnowledgeService Knowledge,
    KitHelp KitHelp,
    ResultCut Cut,
    TimingLog? Timing,
    BridgeVersions Versions,
    IPathSystem? Drives,
    IBridgeLog Log,
    DispatcherOptions Options);

/// <summary>
/// Answers <c>tools/call</c> for every session (SPEC/01 §7): checks the arguments against the shared
/// definitions, sends SolidWorks tools to the job queue (answering within the 20 s inline window, else
/// <c>pending</c>), answers <c>sw_status</c> from the cache and the knowledge tools and <c>kit_help</c>
/// in the bridge, off the caller's thread; caps every result at 20,000 characters and writes one
/// timing-log line per call.
/// </summary>
internal sealed class ToolDispatcher(DispatcherServices services)
{
    /// <summary>The deadlines of the read tools (SPEC/01 §5.3): compute 30 s, each document open 10 min.</summary>
    public static readonly JobDeadlines ReadToolDeadlines = new(30_000, 600_000);

    private const int DefaultQueryTimeoutSeconds = 30;

    /// <summary>Answers one tool call.</summary>
    /// <param name="session">The calling session.</param>
    /// <param name="request">The call.</param>
    /// <param name="cancellationToken">The request's cancellation (the client cancelled or went away); a job keeps running.</param>
    /// <returns>The MCP result: the JSON result as text, <c>isError</c> when not ok.</returns>
    public async Task<CallToolResult> CallAsync(AgentSession session, CallToolRequestParams request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        var clock = Stopwatch.StartNew();
        var answer = await AnswerAsync(session, request, cancellationToken).ConfigureAwait(false);
        var text = answer.Result.ToJsonString();
        Log(session, request.Name, answer, text.Length, clock.ElapsedMilliseconds);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text }],
            IsError = !answer.Result.Ok,
        };
    }

    private async Task<Answer> AnswerAsync(AgentSession session, CallToolRequestParams request, CancellationToken cancellationToken)
    {
        if (services.Catalog.Find(request.Name) is not { } tool)
            return new(ToolResult.Failure(ErrorCode.NotFound, $"SW-Agent has no tool '{request.Name}'."));

        ToolArguments args;
        try
        {
            args = ToolArguments.Bind(tool, request.Arguments);
        }
        catch (ToolArgumentException ex)
        {
            return new(ToolResult.Failure(ErrorCode.InvalidArgument, ex.Message));
        }

        switch (request.Name)
        {
            case "sw_status":
                return new(StatusTool.Answer(services.Worker(), services.Scheduler.Running, session.Caller, services.Versions, services.Knowledge.IsLoaded, services.Drives));
            case "sw_query":
                var timeout = args.Int("timeoutSeconds", DefaultQueryTimeoutSeconds);
                return await RunJobAsync(session, request.Name, JobKind.Query, args, new JobDeadlines(timeout * 1000, ReadToolDeadlines.OpenMs), cancellationToken).ConfigureAwait(false);
            case "sw_feature_tree":
            case "sw_references":
                return await RunJobAsync(session, request.Name, JobKind.Tool, args, ReadToolDeadlines, cancellationToken).ConfigureAwait(false);
            case ToolCatalog.TestSleepTool:
                // The synthetic long job holds the worker on purpose; its deadline is its length plus the usual 30 s.
                var seconds = args.Int("seconds", 180);
                return await RunJobAsync(session, request.Name, JobKind.Tool, args, new JobDeadlines((seconds + 30) * 1000, ReadToolDeadlines.OpenMs), cancellationToken).ConfigureAwait(false);
            case "sw_change":
                return await ChangeAsync(args.String("id")!, args.Int("waitSeconds", 45), cancellationToken).ConfigureAwait(false);
            case "sw_cancel":
                return Cancel(session, args.String("id")!);
            case "kit_help":
                return await OffThread(() => services.KitHelp.Answer(args.String("name"), session.Caller), session, cancellationToken).ConfigureAwait(false);
            case "db_search":
                return await OffThread(() => services.Knowledge.DbSearch(args.String("query"), args.Int("k", KnowledgeTools.DefaultK)), session, cancellationToken).ConfigureAwait(false);
            case "db_entry":
                return await OffThread(() => services.Knowledge.DbEntry(args.String("id"), session.Caller), session, cancellationToken).ConfigureAwait(false);
            case "api_status":
                return await OffThread(() => services.Knowledge.ApiStatus(args.String("member")), session, cancellationToken).ConfigureAwait(false);
            case "gotchas_for":
                return await OffThread(() => services.Knowledge.GotchasFor(args.Strings("members"), args.String("topic")), session, cancellationToken).ConfigureAwait(false);
            case "scripts_list":
                return await OffThread(services.Knowledge.ScriptsList, session, cancellationToken).ConfigureAwait(false);
            default:
                services.Log.Event("tool.unwired", request.Name);
                return new(ToolResult.Failure(ErrorCode.NotFound, $"The tool '{request.Name}' is listed but this bridge does not serve it."));
        }
    }

    // Knowledge tools read files and SQLite synchronously: never on the transport's thread, and their
    // results get the same cap as every other (a call id names the file a cut writes).
    private async Task<Answer> OffThread(Func<ToolResult> answer, AgentSession session, CancellationToken cancellationToken)
    {
        var result = await Task.Run(answer, cancellationToken).ConfigureAwait(false);
        return new(services.Cut.Apply(result, JobId.New().Value, session.Caller));
    }

    private async Task<Answer> RunJobAsync(AgentSession session, string tool, JobKind kind, ToolArguments args, JobDeadlines deadlines, CancellationToken cancellationToken)
    {
        var job = services.Scheduler.Submit(new JobRequest(session.SessionId, tool, kind, args.ToPayload(), session.Caller, deadlines));
        await WaitAsync(job, services.Options.InlineWindow, untilDone: true, cancellationToken).ConfigureAwait(false);
        return job.IsDone
            ? new(job.Result!, job, Final: true)
            : new(Pending(job, string.Create(CultureInfo.InvariantCulture, $"Still {job.Stage.ToWire()} after {services.Options.InlineWindow.TotalSeconds:0} s")), job);
    }

    private async Task<Answer> ChangeAsync(string id, int waitSeconds, CancellationToken cancellationToken)
    {
        if (!JobId.TryParse(id.Trim(), out var jobId))
            return new(ToolResult.Failure(ErrorCode.InvalidArgument, $"'{id}' is not a call id (j_ followed by 26 characters, from a pending answer)."));
        if (services.Scheduler.Find(jobId) is not { } job)
            return new(ToolResult.Failure(ErrorCode.NotFound, $"No call has the id {jobId}: it never existed, or finished more than an hour ago."));

        var wait = TimeSpan.FromSeconds(waitSeconds);
        if (wait > DispatcherOptions.MaxChangeWait)
            wait = DispatcherOptions.MaxChangeWait;
        await WaitAsync(job, wait, untilDone: false, cancellationToken).ConfigureAwait(false);
        return job.IsDone
            ? new(job.Result!, job, Final: true, JobTool: job.Request.Tool)
            : new(Pending(job, $"Still {job.Stage.ToWire()}"), job, JobTool: job.Request.Tool);
    }

    private Answer Cancel(AgentSession session, string id)
    {
        if (!JobId.TryParse(id.Trim(), out var jobId))
            return new(ToolResult.Failure(ErrorCode.InvalidArgument, $"'{id}' is not a call id (j_ followed by 26 characters, from a pending answer)."));
        var result = services.Scheduler.Cancel(jobId, session.SessionId);
        return new(result, services.Scheduler.Find(jobId), JobTool: services.Scheduler.Find(jobId)?.Request.Tool);
    }

    private static ToolResult Pending(Job job, string still) => ToolResult.Success(
        $"{still}: poll sw_change(\"{job.Id}\") for the result.",
        ("pending", true),
        ("id", job.Id.Value),
        ("stage", job.Stage.ToWire()));

    // Waits until the job is done (untilDone) or changes stage, or the time is up.
    private static async Task WaitAsync(Job job, TimeSpan timeout, bool untilDone, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            do
            {
                if (job.IsDone)
                    return;
                await job.ChangedAsync().WaitAsync(limit.Token).ConfigureAwait(false);
            }
            while (untilDone);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // the time is up
        }
    }

    private void Log(AgentSession session, string tool, Answer answer, int characters, long totalMs)
    {
        if (services.Timing is null)
            return;
        var result = answer.Result;
        var outcome = result.Ok
            ? (result.ToJson()["pending"] is not null ? "pending" : "ok")
            : result.Error!.Value.ToWire();
        var job = answer.Job;
        var final = answer.Final && job is not null;
        services.Timing.Write(new TimingRecord(
            DateTimeOffset.UtcNow,
            session.SessionId,
            tool,
            outcome,
            totalMs,
            characters,
            job?.Id.Value,
            answer.JobTool,
            job?.DispatchedAt is not null || final ? (long)job!.QueueWait.TotalMilliseconds : null,
            final ? job!.Timing?.CompileMs : null,
            final ? job!.Timing?.RunMs : null,
            final ? job!.Timing?.SerialiseMs : null,
            final ? job!.Timing?.TotalMs : null));
    }

    private sealed record Answer(ToolResult Result, Job? Job = null, bool Final = false, string? JobTool = null);
}
