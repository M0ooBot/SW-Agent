using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Mcp;

internal sealed class ExtensionRoutedCall(AgentSession session, string extension, string tool, TimeProvider time) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<RoutedServiceJob> _jobs = [];
    private readonly CancellationTokenSource _cancel = new();
    private readonly List<ChannelWriter<(int Progress, string Message)>> _progress = [];
    private bool _completing;
    private volatile bool _running;

    internal string Id { get; } = "e_" + Guid.NewGuid().ToString("N");
    internal AgentSession Session { get; } = session with { Initialized = null };
    internal TaskCompletionSource<ToolResult> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationToken Cancellation => _cancel.Token;
    internal DateTimeOffset? CompletedAt { get; private set; }

    internal void AddJob(RoutedServiceJob job)
    {
        lock (_gate)
            _jobs.Add(job);
    }

    internal RoutedServiceJob[] Jobs()
    {
        lock (_gate)
            return [.. _jobs];
    }

    internal void Running() => _running = true;

    internal ExtensionRouteStatus Status()
    {
        ClientJobReceipt? active = null;
        if (!Finished.Task.IsCompleted)
        {
            try { active = Jobs().Select(job => job.Poll()).LastOrDefault(job => job is { Stage: not JobStage.Done }); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                // A temporary job-ledger fault cannot hide the call or change its ownership.
            }
        }
        return new(Id, extension, tool, AgentSession.SessionRef(Session.SessionId), Session.DisplayClient,
            Finished.Task.IsCompleted ? "done" : active?.ChangeStage ?? active?.Stage.ToWire() ?? (_running ? "running" : "starting"),
            active?.ChangeId);
    }

    internal void Complete(ToolResult result)
    {
        CompletedAt = time.GetUtcNow();
        Finished.TrySetResult(result);
    }

    internal bool BeginCompletion()
    {
        lock (_gate)
        {
            _completing = true;
            return _cancel.IsCancellationRequested;
        }
    }

    internal Task? RequestCancel()
    {
        lock (_gate)
            return _completing ? null : _cancel.CancelAsync();
    }

    internal async Task<ToolResult> WaitAsync(TimeSpan window, IProgressSink? progress, CancellationToken cancellationToken, bool cancelOnDisconnect = false)
    {
        var queue = progress is null ? null : Channel.CreateBounded<(int Progress, string Message)>(
            new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        using var stopProgress = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (queue is not null)
            lock (_gate)
                _progress.Add(queue.Writer);
        var sending = queue is null ? Task.CompletedTask : SendProgressAsync(queue.Reader, progress!, stopProgress.Token);
        try
        {
            return await Finished.Task.WaitAsync(window, time, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancelOnDisconnect && cancellationToken.IsCancellationRequested)
        {
            if (RequestCancel() is { } cancelled)
                await cancelled.ConfigureAwait(false);
            throw;
        }
        catch (TimeoutException)
        {
            var status = Status();
            if (Finished.Task.IsCompletedSuccessfully)
                return Finished.Task.Result;
            var stage = status.Stage;
            var pending = ToolResult.Success($"Extension call {Id} is {stage}. Poll sw_change for the result.",
                ("pending", true), ("id", Id), ("stage", stage));
            return status.ChangeId is { } changeId ? pending.WithField("changeId", changeId) : pending;
        }
        finally
        {
            if (queue is not null)
            {
                lock (_gate)
                    _progress.Remove(queue.Writer);
                queue.Writer.TryComplete();
                await stopProgress.CancelAsync().ConfigureAwait(false);
                await sending.ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
            _cancel.Dispose();
    }

    internal void ReportProgress(int value, string message)
    {
        lock (_gate)
            foreach (var receiver in _progress)
                receiver.TryWrite((value, message));
    }

    private static async Task SendProgressAsync(ChannelReader<(int Progress, string Message)> reader, IProgressSink sink, CancellationToken stop)
    {
        try
        {
            await foreach (var (value, message) in reader.ReadAllAsync(stop).ConfigureAwait(false))
                await sink.SendAsync(value, message).WaitAsync(stop).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Disconnecting an agent loses notifications only.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
