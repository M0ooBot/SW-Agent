using System.Globalization;

namespace SwHiddenOpen;

// This protocol is shared by SW-Agent and SW File Manager. Keep the source identical in both repos.
internal sealed class HiddenOpenLock : IDisposable
{
    internal const string MutexName = @"Local\SwAgent.HiddenOpen.v1";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly Mutex _mutex;
    private readonly string? _marker;

    private HiddenOpenLock(Mutex mutex, string? marker)
    {
        _mutex = mutex;
        _marker = marker;
    }

    private static string MarkerPath((int Pid, DateTimeOffset Started) identity)
    {
        var name = FormattableString.Invariant($"{identity.Pid}-{identity.Started.UtcTicks}.visibility");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwAgent", "HiddenOpen.v1", name);
    }

    internal static bool NeedsRepair((int Pid, DateTimeOffset Started) identity) => File.Exists(MarkerPath(identity));

    internal static HiddenOpenLock Enter(
        (int Pid, DateTimeOffset Started)? identity,
        Action<string> log,
        CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        var marker = identity is { } session ? MarkerPath(session) : null;
        var mutex = new Mutex(false, MutexName);
        var acquired = false;
        try
        {
            try
            {
                // A multiple-handle wait is unsupported on a Windows STA. Short single-handle
                // waits keep cancellation responsive without dispatching work on another thread.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                do
                {
                    cancel.ThrowIfCancellationRequested();
                    var remaining = Timeout - clock.Elapsed;
                    acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(Math.Clamp(remaining.TotalMilliseconds, 0, 100)));
                }
                while (!acquired && clock.Elapsed < Timeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
                log("Acquired the abandoned shared hidden-open mutex.");
            }

            if (!acquired)
                throw new HiddenOpenBusyException();
            return new HiddenOpenLock(mutex, marker);
        }
        catch
        {
            if (acquired)
                mutex.ReleaseMutex();
            mutex.Dispose();
            throw;
        }
    }

    internal void Repair(Action<bool, int> set, Func<int, bool> get, Action<string> log)
    {
        if (_marker is null)
            return;

        string state;
        try
        {
            state = File.ReadAllText(_marker);
        }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }

        if (state.Length != 3 || state.Any(c => c is not ('0' or '1')))
            throw new IOException("The shared SolidWorks visibility recovery record is invalid.");

        log("Repairing the part, assembly and drawing visibility defaults from the shared hidden-open record.");
        Restore(type => state[type - 1] == '1', set, get, log);
    }

    internal void Restore(Func<int, bool> original, Action<bool, int> set, Func<int, bool> get, Action<string> log)
    {
        Exception? failure = null;
        for (var type = 1; type <= 3; type++)
        {
            var visible = original(type);
            try
            {
                set(visible, type);
                if (get(type) != visible)
                    throw new IOException($"SolidWorks did not restore the visibility default for document type {type.ToString(CultureInfo.InvariantCulture)}.");
            }
#pragma warning disable CA1031 // Attempt every document type; keep the record if any operation fails.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure ??= ex;
                log($"Visibility repair failed for document type {type.ToString(CultureInfo.InvariantCulture)}: {ex.Message}");
            }
        }

        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        Complete();
    }

    internal void Record(Func<int, bool> original)
    {
        if (_marker is null)
            return;

        var state = new[] { original(1), original(2), original(3) };
        Directory.CreateDirectory(Path.GetDirectoryName(_marker)!);
        var temporary = _marker + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            foreach (bool visible in state)
                stream.WriteByte(visible ? (byte)'1' : (byte)'0');
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _marker);
    }

    internal void Complete()
    {
        if (_marker is not null)
            File.Delete(_marker);
    }

    public void Dispose()
    {
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}

internal sealed class HiddenOpenBusyException()
    : TimeoutException("Timed out waiting for SW-Agent or SW File Manager to finish a hidden open in SolidWorks.");
