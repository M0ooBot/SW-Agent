using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using SwAgent.Core;
using SwAgent.Core.Ipc;

namespace SwAgent.EndToEnd.Tests.Support;

/// <summary>
/// A test instance's scheduled task (SPEC/02 §2, §11.1, §16): <c>SwAgent-Bridge-&lt;SID&gt;-e2e-&lt;hex&gt;</c>, registered from
/// <c>tools/lib/bridge-task.xml</c> (copied next to the tests) for the Debug bridge next to the tests, with
/// <c>--test-headless --sw-pid &lt;this test process&gt;</c> and the test's switches, so its worker can attach to nothing.
/// Removed on dispose, also when the test fails, after its bridge is stopped through the quit event (and killed,
/// by the task's <c>EnginePID</c>, only if it does not stop). Never the product task. Task Scheduler is driven
/// through its COM API (late-bound), as the user, with no elevation.
/// </summary>
internal sealed class TestTask : IAsyncDisposable
{
    private const int CreateOrUpdate = 6;
    private const int LogonInteractiveToken = 3;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    private TestTask(string instance)
    {
        Instance = instance;
        Sid = CurrentUser.Sid();
        Name = Endpoints.BridgeTaskName(Sid, instance);
    }

    /// <summary>The test instance.</summary>
    public string Instance { get; }

    /// <summary>The user's SID.</summary>
    public string Sid { get; }

    /// <summary>The task's name.</summary>
    public string Name { get; }

    /// <summary>The instance's data root.</summary>
    public DataRoot DataRoot => DataRoot.ForCurrentUser(Instance);

    /// <summary>The bridge's mutex name.</summary>
    public string MutexName => Endpoints.BridgeMutexName(Sid, Instance);

    /// <summary>Whether a bridge of this instance runs (holds its mutex).</summary>
    public bool BridgeRuns
    {
        get
        {
            if (!Mutex.TryOpenExisting(MutexName, out var mutex))
                return false;
            mutex.Dispose();
            return true;
        }
    }

    /// <summary>Removes stale tasks a crashed run left, then registers a fresh one for a new instance.</summary>
    /// <param name="testArguments">The test's own bridge switches (after <c>--instance &lt;name&gt; --test-headless --sw-pid &lt;pid&gt;</c>).</param>
    /// <returns>The task.</returns>
    public static TestTask Register(params string[] testArguments)
    {
        RemoveStale();
        var task = new TestTask("e2e-" + Guid.NewGuid().ToString("N")[..10]);
        var exe = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        string[] args = ["--instance", task.Instance, "--test-headless", "--sw-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), .. testArguments];
        var xml = FillTemplate(new Dictionary<string, string>
        {
            ["TASK_NAME"] = task.Name,
            ["DESCRIPTION"] = "SW-Agent end-to-end test instance " + task.Instance + "; removed by the test (stale ones by the next run).",
            ["DATE"] = DateTime.Now.ToString("s", CultureInfo.InvariantCulture),
            ["USER_SID"] = task.Sid,
            ["BRIDGE_EXE"] = exe,
            ["BRIDGE_ARGUMENTS"] = string.Join(' ', args),
            ["BRIDGE_DIR"] = AppContext.BaseDirectory.TrimEnd('\\'),
        });
        WithRoot(root => root.RegisterTask(task.Name, xml, CreateOrUpdate, null, null, LogonInteractiveToken, null));
        return task;
    }

    /// <summary>The template with its placeholders filled in, XML-escaped.</summary>
    /// <param name="values">Placeholder → value.</param>
    /// <returns>The task XML.</returns>
    public static string FillTemplate(IReadOnlyDictionary<string, string> values)
    {
        var xml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "bridge-task.xml"));
        foreach (var (name, value) in values)
            xml = xml.Replace("{{" + name + "}}", SecurityElement.Escape(value), StringComparison.Ordinal);
        var left = System.Text.RegularExpressions.Regex.Matches(xml, @"\{\{[A-Z_]+\}\}");
        if (left.Count > 0)
            throw new InvalidOperationException("bridge-task.xml has placeholders left: " + string.Join(", ", left.Select(m => m.Value)));
        return xml;
    }

    /// <summary>Enables or disables the task (a dev install disables it while it swaps files).</summary>
    public void SetEnabled(bool enabled) => WithTask(task => task.Enabled = enabled);

    /// <summary>Runs the task, as a shim's trigger does.</summary>
    public void Run() => WithTask(task => task.Run(null));

    /// <summary>The bridge's process id, from the running task's <c>EnginePID</c>, or null when it does not run.</summary>
    public int? BridgePid()
    {
        int? pid = null;
        WithTask(task =>
        {
            var instances = task.GetInstances(0);
            try
            {
                if ((int)instances.Count > 0)
                    pid = (int)(uint)instances.Item(1).EnginePID;
            }
            finally
            {
                Marshal.FinalReleaseComObject(instances);
            }
        });
        return pid;
    }

    /// <summary>Waits until a bridge of this instance runs.</summary>
    public async Task WaitForBridgeAsync(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!BridgeRuns)
        {
            if (clock.Elapsed > timeout)
                throw new TimeoutException($"No bridge of {Instance} within {timeout.TotalSeconds:0} s.");
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary>Sets the bridge's quit event; false when there is none (no bridge listens).</summary>
    public bool SetQuitEvent()
    {
        if (!EventWaitHandle.TryOpenExisting(Endpoints.BridgeQuitEventName(Sid, Instance), out var quit))
            return false;
        using (quit)
            quit.Set();
        return true;
    }

    /// <summary>Kills this instance's bridge, found by the task's <c>EnginePID</c> (never by name).</summary>
    /// <returns>The killed process id.</returns>
    public async Task<int> KillBridgeAsync()
    {
        var pid = BridgePid() ?? throw new InvalidOperationException($"The task {Name} runs no bridge.");
        using var process = OpenBridge(pid) ?? throw new InvalidOperationException($"The task's engine process {pid} is not a running bridge.");
        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        return pid;
    }

    /// <summary>Stops the bridge (quit event, then a kill if it hangs), removes the task and the instance's data root.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopBridgeAsync().ConfigureAwait(false);
        }
        finally
        {
            Delete(Name);
            // A trigger that raced the end of the test (a shim's, just before it closed) may still bring a bridge up.
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(3))
            {
                if (BridgeRuns)
                    await StopBridgeAsync().ConfigureAwait(false);
                await Task.Delay(100).ConfigureAwait(false);
            }
            await DeleteDataRootAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the bridge through its quit event, waiting for its mutex to go; kills it (by the task's <c>EnginePID</c>)
    /// if it does not stop. A bridge the task is starting right now is waited for first.
    /// </summary>
    public async Task StopBridgeAsync()
    {
        var starting = Stopwatch.StartNew();
        while (!BridgeRuns && SafeBridgePid() is not null && starting.Elapsed < TimeSpan.FromSeconds(30))
            await Task.Delay(100).ConfigureAwait(false);
        if (!BridgeRuns)
            return;
        var pid = SafeBridgePid();
        var opened = Stopwatch.StartNew();
        while (!SetQuitEvent() && opened.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(100).ConfigureAwait(false); // the mutex comes before the event
        var clock = Stopwatch.StartNew();
        while (BridgeRuns && clock.Elapsed < TimeSpan.FromSeconds(60))
            await Task.Delay(100).ConfigureAwait(false);
        // The pid was read up to a minute ago: kill it only if it is still a bridge (never a process that reused the id).
        if (BridgeRuns && pid is { } stuck && OpenBridge(stuck) is { } process)
        {
            using (process)
                process.Kill(entireProcessTree: true);
        }
    }

    /// <summary>The process with that id if it is a bridge (by name), else null (gone, or another program now).</summary>
    internal static Process? OpenBridge(int pid)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null; // gone
        }
        try
        {
            if (!process.HasExited && string.Equals(process.ProcessName, "SwAgent.Bridge", StringComparison.OrdinalIgnoreCase))
                return process;
        }
        catch (InvalidOperationException)
        {
            // it exited meanwhile
        }
        process.Dispose();
        return null;
    }

    private int? SafeBridgePid()
    {
        try
        {
            return BridgePid();
        }
        catch (COMException)
        {
            return null; // the task is gone
        }
    }

    private async Task DeleteDataRootAsync()
    {
        for (var attempt = 0; attempt < 20 && Directory.Exists(DataRoot.Root); attempt++)
        {
            try
            {
                Directory.Delete(DataRoot.Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(250).ConfigureAwait(false); // a log still held for a moment by an ending process
            }
        }
    }

    /// <summary>Removes <c>…-e2e-*</c> tasks a crashed run left: their bridge is not running and they are over 10 minutes old.</summary>
    private static void RemoveStale()
    {
        var sid = CurrentUser.Sid();
        var prefix = Endpoints.BridgeTaskName(sid) + "-e2e-";
        var stale = new List<string>();
        WithRoot(root =>
        {
            var tasks = root.GetTasks(1); // TASK_ENUM_HIDDEN
            try
            {
                for (var i = 1; i <= (int)tasks.Count; i++)
                {
                    var task = tasks.Item(i);
                    try
                    {
                        string name = task.Name;
                        if (!name.StartsWith(prefix, StringComparison.Ordinal))
                            continue;
                        var instance = name[(Endpoints.BridgeTaskName(sid).Length + 1)..];
                        if (!InstanceName.IsValid(instance) || Mutex.TryOpenExisting(Endpoints.BridgeMutexName(sid, instance), out _))
                            continue;
                        string? date = task.Definition.RegistrationInfo.Date;
                        if (date is null || !DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var registered) || DateTime.Now - registered > StaleAfter)
                            stale.Add(name);
                    }
                    finally
                    {
                        Marshal.FinalReleaseComObject(task);
                    }
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(tasks);
            }
        });
        foreach (var name in stale)
            Delete(name);
    }

    private static void Delete(string name)
    {
        try
        {
            WithRoot(root => root.DeleteTask(name, 0));
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80070002))
        {
            // already gone
        }
    }

    private void WithTask(Action<dynamic> use) => WithRoot(root =>
    {
        var task = root.GetTask(Name);
        try
        {
            use(task);
        }
        finally
        {
            Marshal.FinalReleaseComObject(task);
        }
    });

    private static void WithRoot(Action<dynamic> use)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        try
        {
            service.Connect();
            var root = service.GetFolder(@"\");
            try
            {
                use(root);
            }
            finally
            {
                Marshal.FinalReleaseComObject(root);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(service);
        }
    }
}
