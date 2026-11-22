using System.Globalization;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Timing;

internal sealed class MonitorFlags(MonitorSettings settings)
{
    public const string SlowSolidWorks = "slow_solidworks";
    public const string BigResult = "big_result";
    public const string RepeatedReads = "repeated_reads";
    public const string ManySmallSteps = "many_small_steps";
    public const string RetryLoop = "retry_loop";
    public const string DirectCom = "direct_com";
    public const string QueueWait = "queue_wait";
    public const string WaitingOnYou = "waiting_on_you";

    private static readonly TimeSpan JobRetention = TimeSpan.FromHours(1);
    private readonly Dictionary<string, SessionFlags> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JobFlags> _jobs = new(StringComparer.Ordinal);
    private DateTimeOffset _nextPrune;

    // Called in observation publication order. All retained fields are timing and classification metadata.
    public ObservedCallFlags OnCall(CallObservation observation)
    {
        var call = observation.Call;
        var turnKey = observation.TurnKey ?? call.Turn;
        Prune(call.Time);
        var session = SessionFor(call, turnKey);
        var job = JobFor(call);
        var flags = new List<MonitorFlag>();
        var hints = new List<string>();
        var pending = call.Outcome == "pending";
        var ignored = !call.IsWorkerObservation && call.Tool is ("sw_status" or "sw_cancel" or "sw_changes_list" or "api_status" or "(unknown tool)");
        var poll = call.Tool == "sw_change";
        if (ignored)
            return new(flags, hints);

        if (call.SolidWorksMs > settings.SlowSolidWorksMs)
        {
            var member = call.SlowMember is { } name && call.SlowMemberMs is { } ms
                ? string.Create(CultureInfo.InvariantCulture, $" {name} took {ms} ms.")
                : string.Empty;
            Raise(SlowSolidWorks, $"SolidWorks took longer than expected.{member} Try a faster Kit operation or a narrower API call.");
        }

        if (!call.IsWorkerObservation && !pending && (job is null || !job.FinalObserved) &&
            observation.OriginalResultCharacters > settings.BigResultTokens * 4L)
            Raise(BigResult, "This result is large. Try detail: summary, a filter, or a query that returns only the needed fields.");

        if (call.QueueWaitMs > settings.QueueWaitMs && (job is null || !job.QueueFlagged))
        {
            Raise(QueueWait, message: "The job waited for its worker slot.");
            if (job is not null)
                job.QueueFlagged = true;
        }

        if (session is not null)
        {
            if (!poll)
                CountStep();
            var effectiveTool = poll ? call.JobTool : call.Tool;
            if (!pending && effectiveTool is not null && (job is null || !job.FinalObserved) &&
                (!poll || job is { SubmittedTurn: { } submitted } && submitted == turnKey && job.SessionId == call.Session &&
                    session.LatestTool == effectiveTool))
                CountFailure(effectiveTool);
        }

        if (job is not null && !pending && !call.IsWorkerObservation)
            job.FinalObserved = true;
        return new(flags, hints);

        void CountStep()
        {
            if (job is not null)
            {
                job.SubmittedTurn = turnKey;
                job.SessionId = call.Session;
            }
            session!.Calls++;
            session.LatestTool = call.Tool;
            if (session.FailedTool is { } failed && failed != call.Tool)
            {
                session.FailedTool = null;
                session.Failures = 0;
            }
            if (observation.Effect == "read")
            {
                session.Reads = session.ReadTool == call.Tool ? session.Reads + 1 : 1;
                session.ReadTool = call.Tool;
                if (session.Reads >= settings.RepeatedReads)
                    Raise(RepeatedReads, "These repeated reads could be combined into one sw_query.");
            }
            else
            {
                session.ReadTool = null;
                session.Reads = 0;
            }

            if (session.Calls >= settings.SmallStepMinimumCalls && call.TurnElapsedMs is { } elapsed &&
                call.EstimatedIdleMs is { } idle && idle > settings.IdleToToolRatio * Math.Max(0, elapsed - idle))
                Raise(ManySmallSteps, "Consider combining these small steps into one query, script, or Kit function.");
        }

        void CountFailure(string tool)
        {
            if (call.Outcome == "ok")
            {
                session!.FailedTool = null;
                session.Failures = 0;
                return;
            }
            if (call.Outcome == "cancelled")
                return;
            if (session!.FailedTool == tool && call.StartedAt < session.LastFailureAt)
                return; // Work already started in parallel was not a retry of this failure.
            session.Failures = session.FailedTool == tool ? session.Failures + 1 : 1;
            session.FailedTool = tool;
            session.LastFailureAt = call.Time;
            if (session.Failures >= settings.FailedAttempts)
                Raise(RetryLoop, "Read the exact error and check the SolidWorks knowledge database before retrying again.");
        }

        void Raise(string code, string? hint = null, string? message = null)
        {
            flags.Add(new MonitorFlag(code, call.Time, Message: message ?? hint));
            if (hint is not null && session is not null && session.Hints.Add(code))
                hints.Add(hint);
        }
    }

    private SessionFlags? SessionFor(MonitorCall call, long? turnKey)
    {
        if (call.Session is not { } id || turnKey is not { } turn)
            return null;
        if (!_sessions.TryGetValue(id, out var session) || session.Turn != turn)
            _sessions[id] = session = new SessionFlags(turn);
        session.LastSeen = call.Time;
        return session;
    }

    private JobFlags? JobFor(MonitorCall call)
    {
        if ((call.IsWorkerObservation ? call.WorkerJobId : call.JobId) is not { } id)
            return null;
        if (!_jobs.TryGetValue(id, out var job))
            _jobs[id] = job = new JobFlags();
        job.LastSeen = call.Time;
        return job;
    }

    private void Prune(DateTimeOffset now)
    {
        if (now < _nextPrune)
            return;
        _nextPrune = now + TimeSpan.FromMinutes(1);
        foreach (var entry in _jobs)
        {
            if (now - entry.Value.LastSeen > JobRetention)
                _jobs.Remove(entry.Key);
        }
        foreach (var entry in _sessions)
        {
            if (now - entry.Value.LastSeen > JobRetention)
                _sessions.Remove(entry.Key);
        }
    }

    private sealed class SessionFlags(long turn)
    {
        public long Turn { get; } = turn;
        public DateTimeOffset LastSeen { get; set; }
        public HashSet<string> Hints { get; } = new(StringComparer.Ordinal);
        public int Calls { get; set; }
        public string? LatestTool { get; set; }
        public string? ReadTool { get; set; }
        public int Reads { get; set; }
        public string? FailedTool { get; set; }
        public int Failures { get; set; }
        public DateTimeOffset LastFailureAt { get; set; }
    }

    private sealed class JobFlags
    {
        public DateTimeOffset LastSeen { get; set; }
        public long? SubmittedTurn { get; set; }
        public string? SessionId { get; set; }
        public bool FinalObserved { get; set; }
        public bool QueueFlagged { get; set; }
    }
}
