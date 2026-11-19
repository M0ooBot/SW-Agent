using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SwAgent.Shim;

// The Task Scheduler 2.0 interfaces the shim calls, declared for source-generated COM interop
// ([GeneratedComInterface] + StrategyBasedComWrappers): the built-in COM interop ([ComImport], RCWs) does not exist
// under Native AOT. Ported from spike 7 (spikes/Spike07.Shim/TaskSchedulerCom.cs), which proved them from a
// WSL-launched AOT shim. The vtable order is taskschd.idl's; every interface derives from IDispatch, whose four
// methods take the first slots after IUnknown. A method only has to be declared up to the last one the shim
// calls; later slots are left out. Every method keeps its HRESULT ([PreserveSig]). VARIANT arguments are
// ComVariant: default(ComVariant) is VT_EMPTY, "not given" for Connect's optional arguments and "no parameters"
// for Run.

/// <summary>IDispatch's slots, never called.</summary>
[GeneratedComInterface]
[Guid("00020400-0000-0000-C000-000000000046")]
internal partial interface IDispatchSlots
{
    [PreserveSig]
    int GetTypeInfoCount(out uint count);

    [PreserveSig]
    int GetTypeInfo(uint index, uint lcid, out nint typeInfo);

    [PreserveSig]
    int GetIDsOfNames(nint riid, nint names, uint count, uint lcid, nint dispIds);

    [PreserveSig]
    int Invoke(int dispIdMember, nint riid, uint lcid, ushort flags, nint dispParams, nint varResult, nint excepInfo, nint argErr);
}

/// <summary>ITaskService, up to Connect.</summary>
[GeneratedComInterface]
[Guid("2FABA4C7-4DA9-4013-9697-20CC3FD40F85")]
internal partial interface ITaskService : IDispatchSlots
{
    [PreserveSig]
    int GetFolder([MarshalAs(UnmanagedType.BStr)] string path, out ITaskFolder? folder);

    [PreserveSig]
    int GetRunningTasks(int flags, out nint tasks);

    [PreserveSig]
    int NewTask(uint flags, out nint definition);

    [PreserveSig]
    int Connect(ComVariant server, ComVariant user, ComVariant domain, ComVariant password);
}

/// <summary>ITaskFolder, up to GetTask.</summary>
[GeneratedComInterface]
[Guid("8CFAC062-A080-4C15-9A88-AA7C2AF80DFC")]
internal partial interface ITaskFolder : IDispatchSlots
{
    [PreserveSig]
    int GetName([MarshalAs(UnmanagedType.BStr)] out string? name);

    [PreserveSig]
    int GetPath([MarshalAs(UnmanagedType.BStr)] out string? path);

    [PreserveSig]
    int GetFolder([MarshalAs(UnmanagedType.BStr)] string path, out nint folder);

    [PreserveSig]
    int GetFolders(int flags, out nint folders);

    [PreserveSig]
    int CreateFolder([MarshalAs(UnmanagedType.BStr)] string name, ComVariant sddl, out nint folder);

    [PreserveSig]
    int DeleteFolder([MarshalAs(UnmanagedType.BStr)] string name, int flags);

    [PreserveSig]
    int GetTask([MarshalAs(UnmanagedType.BStr)] string path, out IRegisteredTask? task);
}

/// <summary>IRegisteredTask, up to Run.</summary>
[GeneratedComInterface]
[Guid("9C86F320-DEE3-4DD1-B972-A303F26B061E")]
internal partial interface IRegisteredTask : IDispatchSlots
{
    [PreserveSig]
    int GetName([MarshalAs(UnmanagedType.BStr)] out string? name);

    [PreserveSig]
    int GetPath([MarshalAs(UnmanagedType.BStr)] out string? path);

    [PreserveSig]
    int GetState(out int state);

    [PreserveSig]
    int GetEnabled(out short enabled);

    [PreserveSig]
    int PutEnabled(short enabled);

    [PreserveSig]
    int Run(ComVariant parameters, out nint running);
}

/// <summary>What one COM trigger did.</summary>
internal enum ComRunOutcome
{
    /// <summary><c>Run</c> returned S_OK: the task runs (or, under <c>IgnoreNew</c>, was already running).</summary>
    Started,

    /// <summary>No task of that name (<c>GetTask</c> gave ERROR_FILE_NOT_FOUND).</summary>
    Missing,

    /// <summary>The task is disabled (<c>SCHED_E_TASK_DISABLED</c>, or <c>Enabled</c> false).</summary>
    Disabled,

    /// <summary>
    /// The task is running already: a bridge it started is coming up, or one that was killed has not been seen to
    /// end yet. <c>Run</c> would be ignored (<c>IgnoreNew</c>), so it is not called.
    /// </summary>
    Running,

    /// <summary>Anything else failed; the detached <c>schtasks /run</c> is tried instead.</summary>
    Failed,
}

/// <summary>
/// The COM trigger (SPEC/02 §11.2): <c>ITaskService.Connect()</c> → <c>GetFolder("\")</c> → <c>GetTask(name)</c> →
/// <c>Run(null)</c>, on a fresh MTA thread of its own so the caller's COM state is never touched.
/// </summary>
internal static class TaskSchedulerCom
{
    /// <summary>SCHED_E_TASK_DISABLED.</summary>
    public const int SchedETaskDisabled = unchecked((int)0x80041326);

    /// <summary>TASK_STATE_RUNNING.</summary>
    public const int TaskStateRunning = 4;

    /// <summary>HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND): no such task.</summary>
    public const int HrFileNotFound = unchecked((int)0x80070002);

    private static readonly Guid ClsidTaskScheduler = new("0F87369F-A4E5-4CFC-BD3E-73E6154572DD");
    private static readonly Guid IidTaskService = new("2FABA4C7-4DA9-4013-9697-20CC3FD40F85");

    /// <summary>Runs the task.</summary>
    /// <param name="taskName">The task's name at the root folder.</param>
    /// <returns>What happened, and a detail for the log.</returns>
    public static (ComRunOutcome Outcome, string Detail) Run(string taskName)
    {
        (ComRunOutcome, string) result = (ComRunOutcome.Failed, "not run");
        var thread = new Thread(() => result = RunOnThisThread(taskName))
        {
            IsBackground = true,
            Name = "SwAgent task trigger",
        };
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30)))
            return (ComRunOutcome.Failed, "the Task Scheduler did not answer within 30 s");
        return result;
    }

    private static (ComRunOutcome, string) RunOnThisThread(string taskName)
    {
        var initHr = ShimNative.CoInitializeEx(0, ShimNative.CoinitMultithreaded);
        if (initHr < 0 && initHr != ShimNative.RpcEChangedMode)
            return (ComRunOutcome.Failed, "CoInitializeEx " + ShimNative.Hex(initHr));
        try
        {
            // Impersonation, as Microsoft's Task Scheduler samples set; RPC_E_TOO_LATE means something set it already.
            _ = ShimNative.CoInitializeSecurity(0, -1, 0, 0, ShimNative.RpcCAuthnLevelPktPrivacy, ShimNative.RpcCImpLevelImpersonate, 0, ShimNative.EoacNone, 0);
            return Trigger(taskName);
        }
        finally
        {
            if (initHr >= 0)
                ShimNative.CoUninitialize();
        }
    }

    private static (ComRunOutcome, string) Trigger(string taskName)
    {
        ITaskService? service = null;
        ITaskFolder? root = null;
        IRegisteredTask? task = null;
        try
        {
            var hr = ShimNative.CoCreateInstance(in ClsidTaskScheduler, 0, ShimNative.ClsctxInprocServer, in IidTaskService, out var unknown);
            if (hr != 0)
                return (ComRunOutcome.Failed, "CoCreateInstance " + ShimNative.Hex(hr));
            try
            {
                service = (ITaskService)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(unknown, CreateObjectFlags.UniqueInstance);
            }
            finally
            {
                Marshal.Release(unknown); // the wrapper took its own reference
            }

            hr = service.Connect(default, default, default, default);
            if (hr != 0)
                return (ComRunOutcome.Failed, "Connect " + ShimNative.Hex(hr));
            hr = service.GetFolder(@"\", out root);
            if (hr != 0 || root is null)
                return (ComRunOutcome.Failed, "GetFolder " + ShimNative.Hex(hr));
            hr = root.GetTask(taskName, out task);
            if (hr == HrFileNotFound)
                return (ComRunOutcome.Missing, "no task " + taskName);
            if (hr != 0 || task is null)
                return (ComRunOutcome.Failed, "GetTask " + ShimNative.Hex(hr));
            if (task.GetEnabled(out var enabled) == 0 && enabled == 0)
                return (ComRunOutcome.Disabled, "the task is disabled");
            if (task.GetState(out var state) == 0 && state == TaskStateRunning)
                return (ComRunOutcome.Running, "the task is running already");
            hr = task.Run(default, out var running);
            if (running != 0)
                Marshal.Release(running);
            return hr switch
            {
                0 => (ComRunOutcome.Started, "Run S_OK"),
                SchedETaskDisabled => (ComRunOutcome.Disabled, "Run SCHED_E_TASK_DISABLED"),
                _ => (ComRunOutcome.Failed, "Run " + ShimNative.Hex(hr)),
            };
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or MarshalDirectiveException or NotSupportedException)
        {
            return (ComRunOutcome.Failed, $"{ex.GetType().Name} {ShimNative.Hex(ex.HResult)}: {ex.Message}");
        }
        finally
        {
            Release(task);
            Release(root);
            Release(service);
        }
    }

    /// <summary>Releases a wrapper's COM reference now, not at the next GC.</summary>
    private static void Release(object? wrapper)
    {
        if (wrapper is ComObject com)
            com.FinalRelease();
    }
}
