using System.Globalization;

namespace SwHiddenOpen;

// This protocol is shared by SW-Agent and SW File Manager. Keep the source identical in both repos.
internal sealed class HiddenOpenLock : IDisposable
{
    internal const string MutexName = @"Local\SwAgent.HiddenOpen.v1";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly Mutex _mutex;
    private string? _marker;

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

    // File Manager resolves this identity through COM. Let it take the timed gate before that
    // COM call, so waiting behind a peer's OpenDoc6 does not bypass the mutex deadline.
    internal void BindSession((int Pid, DateTimeOffset Started) identity) => _marker = MarkerPath(identity);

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

        if (state.Length < 3 || state.Take(3).Any(c => c is not ('0' or '1'))
            || (state.Length != 3 && (state.Length != 36 || state[3] != ':'
                || !Guid.TryParseExact(state.AsSpan(4), "N", out _))))
            throw new IOException("The shared SolidWorks visibility recovery record is invalid.");

        log("Repairing the part, assembly and drawing visibility defaults from the shared hidden-open record.");
        Restore(type => state[type - 1] == '1', set, get, log);
    }

    internal void Restore(Func<int, bool> original, Action<bool, int> set, Func<int, bool> get, Action<string> log, bool complete = true)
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
        if (complete)
            Complete();
    }

    internal bool OwnsRecord(string id)
    {
        if (_marker is null)
            return false;
        try
        {
            var state = File.ReadAllText(_marker);
            return state.Length == 36 && state[3] == ':' && state.AsSpan(4).SequenceEqual(id);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal void Record(Func<int, bool> original, string? ownerId = null)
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
            if (ownerId is not null)
                stream.Write(System.Text.Encoding.ASCII.GetBytes(":" + ownerId));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _marker);
    }

    internal void Complete()
    {
        if (_marker is not null)
            File.Delete(_marker);
    }

    // The visibility mutex ends before model inspection. A read-share handle marks its scope as
    // active until cleanup finishes, so a peer cannot use or close the same invisible document.
    internal IDisposable? Claim(IEnumerable<string> scope)
    {
        if (_marker is null)
            return null;

        var names = scope.Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = ActiveNames();
        if (names.FirstOrDefault(active.Contains) is { } claimed)
            throw new HiddenOpenBusyException($"'{claimed}' is in use by another SolidWorks hidden read.");

        Directory.CreateDirectory(Path.GetDirectoryName(_marker)!);
        var claim = _marker + "." + Guid.NewGuid().ToString("N") + ".claim";
        File.WriteAllLines(claim, names);
        return new FileStream(claim, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    internal IReadOnlySet<string> ActiveNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_marker is null || !Directory.Exists(Path.GetDirectoryName(_marker)))
            return names;

        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(_marker)!, Path.GetFileName(_marker) + ".*.claim"))
        {
            try
            {
                // Only the gate holder starts leases. A lease that can be opened exclusively has
                // ended, and no process can take it again.
                using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                File.Delete(file);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                names.UnionWith(File.ReadLines(file));
            }
        }
        return names;
    }

    public void Dispose()
    {
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}

internal sealed class HiddenOpenClaim : IDisposable
{
    private IDisposable? _lease;

    internal void Acquire(HiddenOpenLock gate, IEnumerable<string> scope) => _lease = gate.Claim(scope);

    public void Dispose() => _lease?.Dispose();
}

internal sealed class HiddenOpenBusyException(string? message = null)
    : TimeoutException(message ?? "Timed out waiting for SW-Agent or SW File Manager to finish a hidden open in SolidWorks.");
