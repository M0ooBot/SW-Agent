using System.Diagnostics;
using System.Globalization;
using SwHiddenOpen;

internal static class Program
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly int[] AllTypes = [1, 2, 3];

    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["owner", var rawPid, var rawStart])
        {
            var pid = int.Parse(rawPid, CultureInfo.InvariantCulture);
            var start = new DateTimeOffset(long.Parse(rawStart, CultureInfo.InvariantCulture), TimeSpan.Zero);
            using var gate = HiddenOpenLock.Enter((pid, start), Console.WriteLine);
            gate.Record(type => type != 2);
            Console.WriteLine("READY");
            Console.ReadLine(); // The caller kills the process before disposal.
            return;
        }

        if (args is not [var peerDll])
            throw new ArgumentException("Pass the peer probe DLL built against SW File Manager's protocol source.");

        var identity = (Environment.ProcessId, DateTimeOffset.UtcNow);
        WithOwner(peerDll, identity, owner =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                using var blocked = HiddenOpenLock.Enter(identity, Console.WriteLine);
                throw new InvalidOperationException("Acquired while the peer still owned the mutex.");
            }
            catch (HiddenOpenBusyException)
            {
                Check(clock.Elapsed >= TimeSpan.FromSeconds(9.9) && clock.Elapsed < TimeSpan.FromSeconds(11),
                    "Contention did not time out in ten seconds.");
            }

            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            try
            {
                using var blocked = HiddenOpenLock.Enter(identity, Console.WriteLine, cancel: cancel.Token);
                throw new InvalidOperationException("Acquired before cancellation.");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token) { }

            // Keep a handle open even between bounded WaitOne calls.
            using var liveHandle = Mutex.OpenExisting(HiddenOpenLock.MutexName);
            var waiting = new ManualResetEventSlim();
            using (waiting)
            {
                var takeOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var waiter = new Thread(() =>
                {
                    try
                    {
                        waiting.Set();
                        var sawAbandonment = false;
                        using var gate = HiddenOpenLock.Enter(identity, message =>
                        {
                            sawAbandonment |= message.Contains("abandoned", StringComparison.Ordinal);
                            Console.WriteLine(message);
                        });
                        Check(sawAbandonment, "A live wait handle did not report abandonment.");
                        Repair(gate);
                        takeOver.SetResult();
                    }
#pragma warning disable CA1031 // Relay waiter failures to the main test thread.
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        takeOver.SetException(ex);
                    }
                }) { IsBackground = true };
                waiter.SetApartmentState(ApartmentState.STA);
                waiter.Start();
                Check(waiting.Wait(ProbeTimeout), "Waiter did not begin.");
                Check(SpinWait.SpinUntil(() => (waiter.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, ProbeTimeout),
                    "Waiter did not reach the mutex.");
                Kill(owner);
                takeOver.Task.WaitAsync(ProbeTimeout).GetAwaiter().GetResult();
                Check(waiter.Join(ProbeTimeout), "Waiter did not exit.");
            }
        });
        Console.WriteLine("PASS contention, cancellation and abandonment with another STA waiting");

        WithOwner(peerDll, identity, Kill);
        Check(!Mutex.TryOpenExisting(HiddenOpenLock.MutexName, out var remaining) || DisposeAndReport(remaining),
            "The mutex retained a handle after its sole owner died.");

        using (var otherPid = HiddenOpenLock.Enter((identity.ProcessId + 1, identity.Item2), Console.WriteLine))
            CheckUnrelated(otherPid);
        using (var otherStart = HiddenOpenLock.Enter((identity.ProcessId, identity.Item2.AddTicks(1)), Console.WriteLine))
            CheckUnrelated(otherStart);

        using (var gate = HiddenOpenLock.Enter(identity, message =>
        {
            Check(!message.Contains("abandoned", StringComparison.Ordinal), "A recreated mutex reported abandonment.");
            Console.WriteLine(message);
        }))
        {
            var attempted = new List<int>();
            try
            {
                gate.Repair((_, type) => attempted.Add(type), _ => false, Console.WriteLine);
                throw new InvalidOperationException("The visibility repair accepted an incorrect read-back.");
            }
            catch (IOException)
            {
                Check(attempted.SequenceEqual(AllTypes), "The repair did not check all the document types.");
                Check(HiddenOpenLock.NeedsRepair(identity), "Failed repair removed its record.");
            }

            Repair(gate);
        }
        Check(!HiddenOpenLock.NeedsRepair(identity), "Successful repair left its record.");
        Console.WriteLine("PASS owner death without another handle, session identity and failed read-back");
    }

    private static bool DisposeAndReport(Mutex handle)
    {
        handle.Dispose();
        return false;
    }

    private static void CheckUnrelated(HiddenOpenLock gate) =>
        gate.Repair((_, _) => throw new InvalidOperationException("Repair touched an unrelated SolidWorks process generation."),
            _ => throw new InvalidOperationException("Repair read an unrelated SolidWorks process generation."), Console.WriteLine);

    private static void Repair(HiddenOpenLock gate)
    {
        var states = new bool[4];
        gate.Repair((visible, type) => states[type] = visible, type => states[type], Console.WriteLine);
        Check(states[1] && !states[2] && states[3], "Visibility defaults were not restored exactly.");
    }

    private static void WithOwner(string peerDll, (int Pid, DateTimeOffset Start) identity, Action<Process> run)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
        };
        foreach (var arg in new[] { peerDll, "owner", identity.Pid.ToString(CultureInfo.InvariantCulture), identity.Start.UtcTicks.ToString(CultureInfo.InvariantCulture) })
            info.ArgumentList.Add(arg);
        using var owner = Process.Start(info) ?? throw new InvalidOperationException("Could not start the peer process.");
        try
        {
            Check(owner.StandardOutput.ReadLineAsync().WaitAsync(ProbeTimeout).GetAwaiter().GetResult() == "READY",
                "Peer did not record visibility under the lock.");
            run(owner);
        }
        finally
        {
            Kill(owner);
        }
    }

    private static void Kill(Process process)
    {
        if (!process.HasExited)
            process.Kill();
        Check(process.WaitForExit((int)ProbeTimeout.TotalMilliseconds), "Peer did not exit.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
