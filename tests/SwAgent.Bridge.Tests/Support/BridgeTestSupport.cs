using System.Collections.Concurrent;
using System.IO.Pipes;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Tests.Support;

/// <summary>A bridge log kept in memory.</summary>
internal sealed class MemoryLog : IBridgeLog
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyList<string> Lines => [.. _lines];

    public void Event(string name, string detail = "") => _lines.Enqueue(name + " " + detail);

    public bool Has(string name) => _lines.Any(l => l.StartsWith(name + " ", StringComparison.Ordinal));
}

/// <summary>An in-memory worker for the scheduler's tests: records what it is sent, and the test plays the worker's part.</summary>
internal sealed class FakePort : IWorkerPort
{
    private WorkerAvailability _availability = WorkerAvailability.ReadyNow(DateTimeOffset.UtcNow);

    public ConcurrentQueue<RunMessage> Sent { get; } = new();

    public ConcurrentQueue<JobId> Cancelled { get; } = new();

    public ConcurrentQueue<(JobId Id, string What)> Deadlines { get; } = new();

    public bool RefuseSends { get; set; }

    public event Action? AvailabilityChanged;

    public event Action<PhaseMessage>? PhaseReceived;

    public event Action<ResultMessage>? ResultReceived;

    public event Action<WorkerEnd>? WorkerEnded;

    public WorkerAvailability Availability => Volatile.Read(ref _availability);

    public void SetAvailability(WorkerAvailability availability)
    {
        Volatile.Write(ref _availability, availability);
        AvailabilityChanged?.Invoke();
    }

    public Task<bool> TrySendAsync(RunMessage run)
    {
        if (RefuseSends || !Availability.Ready)
            return Task.FromResult(false);
        Sent.Enqueue(run);
        return Task.FromResult(true);
    }

    public Task CancelAsync(JobId jobId)
    {
        Cancelled.Enqueue(jobId);
        return Task.CompletedTask;
    }

    public void DeadlinePassed(JobId jobId, string what) => Deadlines.Enqueue((jobId, what));

    public void Phase(JobId id, JobPhase phase) => PhaseReceived?.Invoke(new PhaseMessage(id, phase));

    public void Result(ResultMessage result) => ResultReceived?.Invoke(result);

    public void End(WorkerEnd end) => WorkerEnded?.Invoke(end);
}

/// <summary>Helpers for tests that start fake worker processes.</summary>
internal static class FakeWorkers
{
    /// <summary>
    /// The fake worker, where the product's worker is relative to the bridge: worker\SwAgent.Host.exe
    /// under the tests' folder (the test project copies it there).
    /// </summary>
    public static string ExePath { get; } = BridgeConfig.WorkerExePath(AppContext.BaseDirectory);

    /// <summary>Supervisor options with short times for tests.</summary>
    public static SupervisorOptions Options(bool killEnabled, params string[] args) =>
        new(new WorkerLaunch(ExePath, args), killEnabled)
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            ReadyTimeout = TimeSpan.FromSeconds(10),
            ShutdownWait = TimeSpan.FromSeconds(5),
            RestartBackoff = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(150)],
            StableUptime = TimeSpan.FromSeconds(60),
        };

    /// <summary>Waits until a condition holds.</summary>
    public static async Task Until(Func<bool> condition, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for: {what}");
            await Task.Delay(25);
        }
    }

    /// <summary>A unique test instance name (pipe, mutex).</summary>
    public static string NewInstance() => "t-" + Guid.NewGuid().ToString("N")[..12];
}

/// <summary>A stand-in shim: connects to the agent pipe and writes a hello.</summary>
internal static class FakeShim
{
    public static async Task<NamedPipeClientStream> ConnectAsync(string pipeName, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, cancellationToken);
        return pipe;
    }

    public static AgentHello Hello(string? sessionId = null, int protocol = HelloLine.ProtocolVersion, ClientRole role = ClientRole.Agent) =>
        new(role, protocol, "0.1.0", sessionId ?? Guid.NewGuid().ToString(), Core.Paths.CallerPlatform.Wsl, "Ubuntu", "/mnt");
}
