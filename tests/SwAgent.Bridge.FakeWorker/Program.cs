using System.Globalization;
using System.IO.Pipes;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.FakeWorker;

/// <summary>
/// The fake worker. Takes <c>--pipe &lt;name&gt;</c> and <c>--slot &lt;id&gt;</c> as the real one does (without
/// <c>--slot</c>, or with one that is not a slot, it exits 2 as the real one does), ignores the forwarded test
/// switches (except <c>--test-crash-at-start</c>, which exits 70 as the real worker does), and these:
/// <list type="bullet">
/// <item><c>--fake-starts &lt;file&gt;</c>: append a line per start, its pid and, when the bridge passed
/// <c>--recovering</c>, the word <c>recovering</c>, and with <c>--recovering-instance</c>, <c>instance=&lt;value&gt;</c>
/// (tests count starts and read how each was started).</item>
/// <item><c>--fake-exit &lt;code&gt;</c>: exit at once with that code.</item>
/// <item><c>--fake-no-ready</c>: connect, never send ready.</item>
/// <item><c>--fake-silent-when-recovering</c>: when started with <c>--recovering</c>, connect and send nothing (no recovery stages, no ready).</item>
/// <item><c>--fake-recovery &lt;stages&gt;</c>: before ready, send recovery stages, comma-separated
/// <c>stage:ms</c> (waiting, replaying, left_open, done), each held for ms; <c>waiting=&lt;title&gt;</c>
/// names a dialog replay holds for, <c>done=&lt;text&gt;</c> and <c>left_open=&lt;text&gt;</c> carry a report;
/// <c>crash</c> exits with code 3 there.</item>
/// <item><c>--fake-after-ready &lt;stages&gt;</c>: the same, sent after ready (a replay at a later attach).</item>
/// <item><c>--fake-attached &lt;pid&gt;</c>: report an attached SolidWorks with that pid.</item>
/// <item><c>--fake-ignore-cancel</c>: jobs ignore cancel.</item>
/// <item><c>--fake-ignore-shutdown</c>: neither shutdown nor a closed pipe ends it (it ends when killed).</item>
/// <item><c>--fake-exit-after-ready &lt;ms&gt;</c>: exit with code 9 that long after ready (an idle crash).</item>
/// <item><c>--fake-no-connect</c>: never connect to the pipe; sleep until killed.</item>
/// </list>
/// Like the real worker it sends Phase B's messages (SPEC/02 §4.1), which the bridge must take without
/// breaking: an <c>instances</c> report after ready, and while a job runs a <c>heartbeat</c> every 100 ms
/// and a <c>progress</c> line.
/// Jobs: <c>test_sleep {seconds}</c> sleeps; <c>sw_feature_tree {file}</c> returns rows (<c>file</c>
/// containing "big": 2,000 long rows, uncut); <c>sw_references {file}</c> opens for the ms in the file
/// name (<c>open-&lt;ms&gt;</c>) with opening-document phases; queries run <c>code</c>: <c>hang</c>,
/// <c>sleep:&lt;ms&gt;</c>, <c>crash</c>, <c>overflow</c> (exits 0xC00000FD), else
/// <c>[1,2,3]</c>.
/// </summary>
internal static class Program
{
    private static readonly Lock Gate = new();
    private static readonly string[] ReferenceColumns = ["path", "type", "exists"];
    private static readonly string[] FeatureColumns = ["name", "type", "suppressed", "error"];
    private static readonly int[] QueryValue = [1, 2, 3];
    private static FramedChannel? _channel;
    private static (JobId Id, CancellationTokenSource Cancel)? _job;
    private static bool _ignoreCancel;

    private static int Main(string[] args)
    {
        string? pipe = null;
        string? starts = null;
        int? exit = null;
        var noReady = false;
        var silentWhenRecovering = false;
        string? recovery = null;
        int? attached = null;
        var ignoreShutdown = false;
        int? exitAfterReady = null;
        var noConnect = false;
        var recovering = false;
        string? recoveringInstance = null;
        string? afterReady = null;
        string? slot = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe": pipe = args[++i]; break;
                case "--fake-starts": starts = args[++i]; break;
                case "--fake-exit": exit = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--test-crash-at-start": exit ??= 70; break;
                case "--fake-no-ready": noReady = true; break;
                case "--fake-silent-when-recovering": silentWhenRecovering = true; break;
                case "--fake-recovery": recovery = args[++i]; break;
                case "--fake-attached": attached = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-ignore-cancel": _ignoreCancel = true; break;
                case "--fake-ignore-shutdown": ignoreShutdown = true; break;
                case "--fake-exit-after-ready": exitAfterReady = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--fake-no-connect": noConnect = true; break;
                case "--recovering": recovering = true; break;
                case "--recovering-instance": recoveringInstance = args[++i]; break;
                case "--fake-after-ready": afterReady = args[++i]; break;
                case "--slot": slot = args[++i]; break;
                case "--instance" or "--sw-pid" or "--test-delay-open" or "--selection": i++; break;
                default: break;
            }
        }
        if (recovering && silentWhenRecovering)
        {
            // A recovering worker whose process is slow to say anything: it connects, then says nothing.
            noReady = true;
            recovery = null;
        }
        if (starts is not null)
            AppendStart(starts, recovering, recoveringInstance);
        if (exit is { } code)
            return code;
        if (pipe is null || !SlotId.TryParse(slot, out _))
            return 2;
        if (noConnect)
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        using var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        stream.Connect(10_000);
        _channel = new FramedChannel(stream, leaveOpen: true);

        if (SendStages(recovery))
            return 3;

        if (!noReady)
        {
            Send(new ReadyMessage("0.1.0", attached is null ? ConnectionState.NoSolidWorks : ConnectionState.Attached));
            if (attached is { } pid)
            {
                Send(new StateMessage(ConnectionState.Attached, pid, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero), "34.0.0"));
                Send(new StatusMessage(1, DateTimeOffset.UtcNow, new ActiveDocumentInfo(@"C:\Work\part.SLDPRT", DocumentKind.Part, "Default")));
            }
            Send(new InstancesMessage(
                attached is { } shown ? [new InstanceInfo(shown, InRot: true, Usable: true, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero), "34.1.0.53", "34.0.0", StartupDone: true, Title: "SOLIDWORKS Premium 2026")] : [],
                DateTimeOffset.UtcNow));
            // The bridge sends no selection yet (B3); a worker's answer to one must still be read without harm.
            Send(new SelectionResultMessage(true, Attached: attached is { } on ? new InstanceRef(on, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero)) : null));
            if (afterReady is not null)
            {
                _ = Task.Run(() =>
                {
                    if (SendStages(afterReady))
                        Environment.Exit(3);
                });
            }
            if (exitAfterReady is { } ms)
            {
                _ = Task.Run(() =>
                {
                    Thread.Sleep(ms);
                    Environment.Exit(9);
                });
            }
        }

        while (true)
        {
            IpcMessage? message;
            try
            {
                message = _channel.ReceiveAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or IpcProtocolException or IpcChannelFaultedException or ObjectDisposedException)
            {
                message = null;
            }
            switch (message)
            {
                case null:
                case ShutdownMessage:
                    if (!ignoreShutdown)
                        return 0;
                    Thread.Sleep(Timeout.Infinite);
                    return 0;
                case RunMessage run:
                    var cancel = new CancellationTokenSource();
                    lock (Gate)
                        _job = (run.JobId, cancel);
                    _ = Task.Run(() => RunJob(run, cancel.Token));
                    break;
                case CancelMessage c:
                    lock (Gate)
                    {
                        if (_job is { } job && job.Id == c.JobId && !_ignoreCancel)
                            job.Cancel.Cancel();
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Appends this start's line to the starts file, which the test reads while workers come and go:
    /// shared for reading, one write per line. Writers take turns: another fake's open fails while
    /// one holds the file, and is retried.
    /// </summary>
    // Sends recovery stages (see the class remarks); true when a step says to crash.
    private static bool SendStages(string? stages)
    {
        foreach (var step in (stages ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = step.Split(':');
            var name = parts[0].Split('=', 2);
            if (name[0] == "crash")
                return true;
            var stage = name[0] switch
            {
                "waiting" => RecoveryStage.Waiting,
                "replaying" => RecoveryStage.Replaying,
                "left_open" => RecoveryStage.LeftOpen,
                _ => RecoveryStage.Done,
            };
            var text = name.Length > 1 ? name[1] : null;
            Send(stage == RecoveryStage.Waiting
                ? new RecoveryMessage(stage, DateTimeOffset.UtcNow, text)
                : new RecoveryMessage(stage, DateTimeOffset.UtcNow, Report: stage == RecoveryStage.Replaying ? null : text));
            if (parts.Length > 1)
                Thread.Sleep(int.Parse(parts[1], CultureInfo.InvariantCulture));
        }
        return false;
    }

    private static void AppendStart(string path, bool recovering, string? recoveringInstance)
    {
        var line = System.Text.Encoding.UTF8.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + (recovering ? " recovering" : "") + (recoveringInstance is null ? "" : " instance=" + recoveringInstance) + "\n");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
                stream.Write(line);
                return;
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static void RunJob(RunMessage run, CancellationToken cancel)
    {
        Send(new PhaseMessage(run.JobId, JobPhase.Running));
        Send(new ProgressMessage(run.JobId, "fake worker: running"));
        using var done = new CancellationTokenSource();
        var heartbeat = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (await timer.WaitForNextTickAsync(done.Token).ConfigureAwait(false))
                Send(new HeartbeatMessage(run.JobId, DateTimeOffset.UtcNow.AddSeconds(-3)));
        }, CancellationToken.None);
        ResultMessage result;
        try
        {
            result = run.Kind == JobKind.Query ? Query(run, cancel) : Tool(run, cancel);
        }
        catch (OperationCanceledException)
        {
            result = ResultMessage.Failure(run.JobId, new JobError(ErrorCode.Cancelled, "The job was cancelled."), new JobTiming(0, 1, 0, 1));
        }
        done.Cancel();
        try
        {
            heartbeat.Wait(CancellationToken.None);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            // the heartbeat stopped with the job
        }
        lock (Gate)
            _job = null;
        Send(result);
    }

    private static ResultMessage Tool(RunMessage run, CancellationToken cancel)
    {
        switch (run.Tool)
        {
            case "test_sleep":
                var seconds = run.Payload.TryGetProperty("seconds", out var s) ? s.GetInt32() : 180;
                Sleep(seconds * 1000, cancel);
                return Value(run, new { summary = $"slept {seconds} s" });
            case "sw_references":
                var file = run.Payload.GetProperty("file").GetString()!;
                var ms = int.Parse(file[(file.IndexOf("open-", StringComparison.Ordinal) + 5)..].Split('.')[0], CultureInfo.InvariantCulture);
                Send(new PhaseMessage(run.JobId, JobPhase.OpeningDocument));
                Sleep(ms, cancel);
                Send(new PhaseMessage(run.JobId, JobPhase.Running));
                return Value(run, new { summary = "1 reference", columns = ReferenceColumns, rows = new[] { new object[] { @"C:\Work\a.SLDPRT", "part", true } }, total = 1 });
            default:
                var big = run.Payload.TryGetProperty("file", out var f) && f.GetString()!.Contains("big", StringComparison.Ordinal);
                var count = big ? 2000 : 3;
                var rows = Enumerable.Range(0, count).Select(i => new object[] { $"Feature{i}" + (big ? new string('x', 40) : ""), "Extrusion", false, 0 }).ToArray();
                return Value(run, new { summary = $"{count} features", columns = FeatureColumns, rows, total = count });
        }
    }

    private static ResultMessage Query(RunMessage run, CancellationToken cancel)
    {
        var code = run.Payload.GetProperty("code").GetString()!;
        switch (code)
        {
            case "hang":
                while (true)
                    Thread.Sleep(50);
            case "crash":
                Environment.Exit(3);
                return null!;
            case "overflow":
                Environment.Exit(unchecked((int)0xC00000FD));
                return null!;
            default:
                if (code.StartsWith("sleep:", StringComparison.Ordinal))
                    Sleep(int.Parse(code[6..], CultureInfo.InvariantCulture), cancel);
                return Value(run, QueryValue);
        }
    }

    private static void Sleep(int ms, CancellationToken cancel)
    {
        if (_ignoreCancel)
        {
            Thread.Sleep(ms);
            return;
        }
        cancel.WaitHandle.WaitOne(ms);
        cancel.ThrowIfCancellationRequested();
    }

    private static ResultMessage Value(RunMessage run, object value) =>
        ResultMessage.Success(run.JobId, JsonSerializer.SerializeToElement(value), new JobTiming(0, 5, 1, 6));

    private static void Send(IpcMessage message)
    {
        try
        {
            _channel!.SendAsync(message).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or IpcChannelFaultedException or ObjectDisposedException)
        {
            Environment.Exit(0);
        }
    }
}
