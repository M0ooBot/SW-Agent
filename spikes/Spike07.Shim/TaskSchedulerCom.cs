using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using static SwAgent.Spikes.Spike07.ShimNative;

namespace SwAgent.Spikes.Spike07;

// The Task Scheduler 2.0 interfaces the shim calls, declared for source-generated COM interop
// ([GeneratedComInterface] + StrategyBasedComWrappers): the built-in COM interop ([ComImport], RCWs) does not exist
// under Native AOT. The vtable order is taskschd.idl's (checked against the mingw-w64 copy of it); every interface
// derives from IDispatch, whose four methods take the first slots after IUnknown. A method only has to be declared up
// to the last one the shim calls; later slots are left out. Every method keeps its HRESULT ([PreserveSig]) so the log
// shows it. VARIANT arguments are ComVariant, the blittable VARIANT the source generator passes by value as it is:
// default(ComVariant) is VT_EMPTY, "not given" for Connect's optional arguments and "no parameters" for Run.

/// <summary>IDispatch's slots, never called.</summary>
[GeneratedComInterface]
[Guid("00020400-0000-0000-C000-000000000046")]
internal partial interface IDispatchSlots
{
    [PreserveSig] int GetTypeInfoCount(out uint count);
    [PreserveSig] int GetTypeInfo(uint index, uint lcid, out nint typeInfo);
    [PreserveSig] int GetIDsOfNames(nint riid, nint names, uint count, uint lcid, nint dispIds);
    [PreserveSig] int Invoke(int dispIdMember, nint riid, uint lcid, ushort flags, nint dispParams, nint varResult, nint excepInfo, nint argErr);
}

[GeneratedComInterface]
[Guid("2FABA4C7-4DA9-4013-9697-20CC3FD40F85")]
internal partial interface ITaskService : IDispatchSlots
{
    [PreserveSig] int GetFolder([MarshalAs(UnmanagedType.BStr)] string path, out ITaskFolder? folder);
    [PreserveSig] int GetRunningTasks(int flags, out nint tasks);
    [PreserveSig] int NewTask(uint flags, out nint definition);
    [PreserveSig] int Connect(ComVariant server, ComVariant user, ComVariant domain, ComVariant password);
    [PreserveSig] int get_Connected(out short connected);
    [PreserveSig] int get_TargetServer([MarshalAs(UnmanagedType.BStr)] out string? server);
    [PreserveSig] int get_ConnectedUser([MarshalAs(UnmanagedType.BStr)] out string? user);
    [PreserveSig] int get_ConnectedDomain([MarshalAs(UnmanagedType.BStr)] out string? domain);
    [PreserveSig] int get_HighestVersion(out uint version);
}

[GeneratedComInterface]
[Guid("8CFAC062-A080-4C15-9A88-AA7C2AF80DFC")]
internal partial interface ITaskFolder : IDispatchSlots
{
    [PreserveSig] int get_Name([MarshalAs(UnmanagedType.BStr)] out string? name);
    [PreserveSig] int get_Path([MarshalAs(UnmanagedType.BStr)] out string? path);
    [PreserveSig] int GetFolder([MarshalAs(UnmanagedType.BStr)] string path, out nint folder);
    [PreserveSig] int GetFolders(int flags, out nint folders);
    [PreserveSig] int CreateFolder([MarshalAs(UnmanagedType.BStr)] string name, ComVariant sddl, out nint folder);
    [PreserveSig] int DeleteFolder([MarshalAs(UnmanagedType.BStr)] string name, int flags);
    [PreserveSig] int GetTask([MarshalAs(UnmanagedType.BStr)] string path, out IRegisteredTask? task);
}

[GeneratedComInterface]
[Guid("9C86F320-DEE3-4DD1-B972-A303F26B061E")]
internal partial interface IRegisteredTask : IDispatchSlots
{
    [PreserveSig] int get_Name([MarshalAs(UnmanagedType.BStr)] out string? name);
    [PreserveSig] int get_Path([MarshalAs(UnmanagedType.BStr)] out string? path);
    [PreserveSig] int get_State(out int state);
    [PreserveSig] int get_Enabled(out short enabled);
    [PreserveSig] int put_Enabled(short enabled);
    [PreserveSig] int Run(ComVariant parameters, out IRunningTask? running);
    [PreserveSig] int RunEx(ComVariant parameters, int flags, int sessionId, [MarshalAs(UnmanagedType.BStr)] string? user, out nint running);
    [PreserveSig] int GetInstances(int flags, out nint tasks);
    [PreserveSig] int get_LastRunTime(out double date);
    [PreserveSig] int get_LastTaskResult(out int result);
    [PreserveSig] int get_NumberOfMissedRuns(out int runs);
    [PreserveSig] int get_NextRunTime(out double date);
    [PreserveSig] int get_Definition(out nint definition);
    [PreserveSig] int get_Xml([MarshalAs(UnmanagedType.BStr)] out string? xml);
}

[GeneratedComInterface]
[Guid("653758FB-7B9A-4F1E-A471-BEEB8E9B834E")]
internal partial interface IRunningTask : IDispatchSlots
{
    [PreserveSig] int get_Name([MarshalAs(UnmanagedType.BStr)] out string? name);
    [PreserveSig] int get_InstanceGuid([MarshalAs(UnmanagedType.BStr)] out string? guid);
    [PreserveSig] int get_Path([MarshalAs(UnmanagedType.BStr)] out string? path);
    [PreserveSig] int get_State(out int state);
    [PreserveSig] int get_CurrentAction([MarshalAs(UnmanagedType.BStr)] out string? action);
    [PreserveSig] int Stop();
    [PreserveSig] int Refresh();
    [PreserveSig] int get_EnginePID(out uint pid);
}

/// <summary>
/// Trigger (a): <c>ITaskService.Connect</c> → <c>GetFolder("\")</c> → <c>GetTask</c> → <c>IRegisteredTask.Run</c>, each
/// step logged with its HRESULT and time. <see cref="Probe"/> walks the same path and reads the task without running
/// it, which is safe to call with no task registered (it then fails at GetTask, logged).
/// </summary>
internal static class TaskSchedulerCom
{
    private static readonly Guid ClsidTaskScheduler = new("0F87369F-A4E5-4CFC-BD3E-73E6154572DD");
    private static readonly Guid IidTaskService = new("2FABA4C7-4DA9-4013-9697-20CC3FD40F85");

    /// <summary>Runs the task. True when <c>Run</c> returned S_OK.</summary>
    public static bool Run(SpikeLog log, string taskName) => WithTask(log, taskName, task =>
    {
        ReadTask(log, task, includeXml: false);
        var clock = Stopwatch.StartNew();
        int hr = task.Run(default, out var running);
        log.Event("com.run", ("hr", Hex(hr)), ("ms", clock.Elapsed.TotalMilliseconds), ("runningTask", running is not null));
        if (running is not null)
        {
            try
            {
                // Refresh, then read what the running instance says about itself; the engine PID can be compared
                // with the PID the bridge logs.
                int refreshHr = running.Refresh();
                int guidHr = running.get_InstanceGuid(out string? guid);
                int stateHr = running.get_State(out int state);
                int pidHr = running.get_EnginePID(out uint enginePid);
                log.Event("com.runningTask",
                    ("refreshHr", Hex(refreshHr)),
                    ("instanceGuid", guidHr == 0 ? guid : Hex(guidHr)),
                    ("state", stateHr == 0 ? StateName(state) : Hex(stateHr)),
                    ("enginePid", pidHr == 0 ? enginePid : (object)Hex(pidHr)));
            }
            finally
            {
                Release(running);
            }
        }
        int afterHr = task.get_State(out int after);
        log.Event("com.stateAfterRun", ("state", afterHr == 0 ? StateName(after) : Hex(afterHr)));
        return hr == 0;
    });

    /// <summary>Reads the registered task (name, state, last run, XML) without running it.</summary>
    public static bool Probe(SpikeLog log, string taskName) => WithTask(log, taskName, task =>
    {
        ReadTask(log, task, includeXml: true);
        return true;
    });

    private static bool WithTask(SpikeLog log, string taskName, Func<IRegisteredTask, bool> use)
    {
        int initHr = CoInitializeEx(0, COINIT_MULTITHREADED);
        // Impersonate, as Microsoft's Task Scheduler samples do; RPC_E_TOO_LATE means something set it already.
        int securityHr = CoInitializeSecurity(0, -1, 0, 0, RPC_C_AUTHN_LEVEL_PKT_PRIVACY, RPC_C_IMP_LEVEL_IMPERSONATE, 0, EOAC_NONE, 0);
        log.Event("com.init", ("coInitializeEx", Hex(initHr)), ("coInitializeSecurity", Hex(securityHr)));
        if (initHr < 0 && initHr != RPC_E_CHANGED_MODE) return false;

        ITaskService? service = null;
        ITaskFolder? root = null;
        IRegisteredTask? task = null;
        try
        {
            var clock = Stopwatch.StartNew();
            int hr = CoCreateInstance(in ClsidTaskScheduler, 0, CLSCTX_INPROC_SERVER, in IidTaskService, out nint unknown);
            log.Event("com.create", ("hr", Hex(hr)), ("ms", clock.Elapsed.TotalMilliseconds));
            if (hr != 0) return false;
            try
            {
                service = (ITaskService)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(unknown, CreateObjectFlags.UniqueInstance);
            }
            finally
            {
                Marshal.Release(unknown); // the wrapper took its own reference
            }

            clock.Restart();
            hr = service.Connect(default, default, default, default);
            int connectedHr = service.get_Connected(out short connected);
            int userHr = service.get_ConnectedUser(out string? user);
            int versionHr = service.get_HighestVersion(out uint version);
            log.Event("com.connect",
                ("hr", Hex(hr)),
                ("ms", clock.Elapsed.TotalMilliseconds),
                ("connected", connectedHr == 0 ? connected != 0 : (object)Hex(connectedHr)),
                ("user", userHr == 0 ? user : Hex(userHr)),
                ("highestVersion", versionHr == 0 ? $"{version >> 16}.{version & 0xFFFF}" : Hex(versionHr)));
            if (hr != 0) return false;

            clock.Restart();
            hr = service.GetFolder(@"\", out root);
            log.Event("com.getFolder", ("hr", Hex(hr)), ("ms", clock.Elapsed.TotalMilliseconds));
            if (hr != 0 || root is null) return false;

            clock.Restart();
            hr = root.GetTask(taskName, out task);
            log.Event("com.getTask", ("task", taskName), ("hr", Hex(hr)), ("ms", clock.Elapsed.TotalMilliseconds),
                ("meaning", hr == unchecked((int)0x80070002) ? "no such task (not registered?)" : null));
            if (hr != 0 || task is null) return false;

            return use(task);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or MarshalDirectiveException or NotSupportedException)
        {
            log.Event("com.exception", ("type", ex.GetType().FullName), ("hr", Hex(ex.HResult)), ("message", ex.Message));
            return false;
        }
        finally
        {
            Release(task);
            Release(root);
            Release(service);
        }
    }

    /// <summary>SCHED_S_TASK_HAS_NOT_RUN: the success code (not an error) get_LastRunTime and get_LastTaskResult return
    /// for a task that has never run.</summary>
    private const int SchedSTaskHasNotRun = 0x00041303;

    private static void ReadTask(SpikeLog log, IRegisteredTask task, bool includeXml)
    {
        int nameHr = task.get_Path(out string? path);
        int stateHr = task.get_State(out int state);
        int enabledHr = task.get_Enabled(out short enabled);
        int lastRunHr = task.get_LastRunTime(out double lastRun);
        int resultHr = task.get_LastTaskResult(out int lastResult);
        string? xml = null;
        int xmlHr = includeXml ? task.get_Xml(out xml) : 0;
        log.Event("com.task",
            ("path", nameHr == 0 ? path : Hex(nameHr)),
            ("state", stateHr == 0 ? StateName(state) : Hex(stateHr)),
            ("enabled", enabledHr == 0 ? enabled != 0 : (object)Hex(enabledHr)),
            ("lastRunTime", lastRunHr == SchedSTaskHasNotRun ? "never"
                : lastRunHr < 0 ? Hex(lastRunHr)
                : lastRun > 0 ? DateTime.FromOADate(lastRun) : "never"),
            ("lastTaskResult", resultHr == SchedSTaskHasNotRun ? "never run"
                : resultHr < 0 ? "unreadable " + Hex(resultHr) : Hex(lastResult)),
            ("xml", includeXml ? (xmlHr == 0 ? xml : Hex(xmlHr)) : null));
    }

    private static string StateName(int state) => state switch
    {
        0 => "unknown",
        1 => "disabled",
        2 => "queued",
        3 => "ready",
        4 => "running",
        _ => state.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>Releases a wrapper's COM reference now, not at the next GC.</summary>
    private static void Release(object? wrapper)
    {
        if (wrapper is ComObject com) com.FinalRelease();
    }
}
