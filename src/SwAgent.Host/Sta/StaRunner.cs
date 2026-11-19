using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using SwAgent.Host.Interop;
using static SwAgent.Host.Interop.NativeMethods;

namespace SwAgent.Host.Sta;

/// <summary>
/// The worker's one SolidWorks thread (SPEC/01 §4, §5.2; DESIGN.md §4.1): a dedicated STA thread
/// with a Win32 message pump and the OLE message filter. Every SolidWorks COM call runs here.
/// </summary>
/// <remarks>
/// <para>Ported from SW File Manager's <c>StaComRunner</c>, which waited on a <c>BlockingCollection</c>
/// and so never pumped messages. While it waits for work this thread sits in
/// <c>MsgWaitForMultipleObjectsEx</c> on its wake event and its message queue, and dispatches every
/// message that arrives, so window messages and COM's own messages for this apartment are never
/// left waiting.</para>
/// <para>Work is signalled by an event, not by a message, so it never runs re-entrantly: while a
/// work item waits inside an outgoing COM call, COM's modal loop dispatches messages but cannot
/// start the next item; that waits until the current one returns. Items run one at a time, in the
/// order they were queued.</para>
/// <para>The message filter (<see cref="ComMessageFilter"/>) is registered when the thread starts and
/// restored when it ends. The thread also owns a message-only window (SPEC/02 §4.2): the heartbeat
/// thread posts <see cref="HeartbeatSignal.Message"/> to it, so COM calls <c>MessagePending</c> while an
/// outgoing call waits (a window message survives a modal loop that would drop a thread message); the
/// pump hands the message to the window procedure while the thread is idle.</para>
/// </remarks>
internal sealed class StaRunner : IDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentQueue<WorkItem> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private static readonly ConcurrentDictionary<nint, HeartbeatSignal> Windows = new();
    private volatile bool _stopping;

    /// <summary>Starts the thread, registers the filter and waits until both are done.</summary>
    /// <param name="name">The thread name (shows in debuggers and dumps).</param>
    /// <param name="filter">The message filter to register on the thread.</param>
    /// <exception cref="COMException">The filter could not be registered.</exception>
    /// <exception cref="TimeoutException">The thread did not start within 10 s.</exception>
    public StaRunner(string name, ComMessageFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        Filter = filter;
        // A 256 MiB stack reserve (SPEC/01 §8.2): queries, their materialisation and serialisation run
        // here, and deep but finite recursion in a query must work; address space only until used.
        _thread = new Thread(ThreadMain, ThreadStacks.StaThreadBytes) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        try
        {
            _started.Task.Wait(StartTimeout);
            if (!_started.Task.IsCompleted)
                throw new TimeoutException($"The STA thread '{name}' did not start within {StartTimeout.TotalSeconds:0} s.");
        }
        catch (AggregateException ex) when (ex.InnerExceptions.Count == 1)
        {
            _stopping = true;
            _wake.Dispose();
            throw ex.InnerExceptions[0];
        }
    }

    /// <summary>The message filter registered on this thread.</summary>
    public ComMessageFilter Filter { get; }

    /// <summary>Whether the caller is on this runner's thread.</summary>
    public bool IsCurrentThread => Environment.CurrentManagedThreadId == _thread.ManagedThreadId;

    /// <summary>
    /// Runs <paramref name="work"/> on the STA thread after everything queued before it. Called on
    /// the STA thread itself, it runs at once (inline), since waiting would deadlock.
    /// </summary>
    /// <typeparam name="T">The result type; return plain data, never a COM object, to other threads.</typeparam>
    /// <param name="work">The work.</param>
    /// <returns>Its result, or its exception.</returns>
    /// <exception cref="ObjectDisposedException">The runner is stopping or stopped.</exception>
    public Task<T> RunAsync<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (IsCurrentThread)
        {
            try
            {
                return Task.FromResult(work());
            }
#pragma warning disable CA1031 // The exception is the task's result.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                return Task.FromException<T>(ex);
            }
        }

        var item = new WorkItem<T>(work);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            _queue.Enqueue(item);
        }
        _wake.Set();
        return item.Task;
    }

    /// <summary>Runs <paramref name="work"/> on the STA thread; see <see cref="RunAsync{T}(Func{T})"/>.</summary>
    /// <param name="work">The work.</param>
    /// <returns>A task that completes when it has run.</returns>
    public Task RunAsync(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        return RunAsync(() =>
        {
            work();
            return true;
        });
    }

    /// <summary>
    /// Stops the thread: the item running (if any) finishes, items still queued fail with
    /// <see cref="ObjectDisposedException"/>, the previous message filter is restored. Waits up to
    /// 10 s; a thread wedged inside a COM call is left behind (it is a background thread and dies
    /// with the process).
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopping)
                return;
            _stopping = true;
        }
        _wake.Set();
        if (!IsCurrentThread && _thread.Join(StopTimeout))
            _wake.Dispose();
    }

    private void ThreadMain()
    {
        IOleMessageFilter? previous;
        try
        {
            Marshal.ThrowExceptionForHR(CoRegisterMessageFilter(Filter, out previous));
        }
#pragma warning disable CA1031 // Reported to the constructor, which rethrows it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _started.TrySetException(ex);
            return;
        }

        MessageWindow window;
        try
        {
            window = MessageWindow.Create();
        }
#pragma warning disable CA1031 // Reported to the constructor, which rethrows it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _ = CoRegisterMessageFilter(previous, out _);
            _started.TrySetException(ex);
            return;
        }

        var handleAdded = false;
        try
        {
            Windows[window.Handle] = Filter.Heartbeat;
            Filter.Heartbeat.Window = window.Handle;
            _wake.SafeWaitHandle.DangerousAddRef(ref handleAdded);
            _started.TrySetResult();
            Loop(_wake.SafeWaitHandle.DangerousGetHandle());
        }
        finally
        {
            Abandon();
            Filter.Heartbeat.Window = 0;
            Windows.TryRemove(window.Handle, out _);
            window.Dispose();
            if (handleAdded)
                _wake.SafeWaitHandle.DangerousRelease();
            _ = CoRegisterMessageFilter(previous, out _);
        }
    }

    // The message-only window's procedure: the heartbeat's message, taken while the thread is idle.
    [UnmanagedCallersOnly]
    private static nint WindowProcedure(nint hwnd, uint message, nint wParam, nint lParam)
    {
        if (message == HeartbeatSignal.Message)
        {
            if (Windows.TryGetValue(hwnd, out var signal))
                signal.OnWindowMessage();
            return 0;
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    /// <summary>A message-only window of the calling thread, with a window class of its own; destroyed on that thread.</summary>
    private sealed class MessageWindow : IDisposable
    {
        private readonly nint _className;
        private readonly nint _module;

        private MessageWindow(nint className, nint module, nint handle)
        {
            _className = className;
            _module = module;
            Handle = handle;
        }

        public nint Handle { get; }

        public static unsafe MessageWindow Create()
        {
            var module = GetModuleHandle(0);
            var className = Marshal.StringToHGlobalUni("SwAgentSta_" + Guid.NewGuid().ToString("N"));
            var windowClass = new WndClassEx
            {
                Size = (uint)sizeof(WndClassEx),
                WndProc = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WindowProcedure,
                Instance = module,
                ClassName = className,
            };
            if (RegisterClassEx(in windowClass) == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                Marshal.FreeHGlobal(className);
                throw new Win32Exception(error, "RegisterClassEx failed for the STA thread's message-only window.");
            }
            var handle = CreateWindowEx(0, className, 0, 0, 0, 0, 0, 0, HwndMessage, 0, module, 0);
            if (handle == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                UnregisterClass(className, module);
                Marshal.FreeHGlobal(className);
                throw new Win32Exception(error, "CreateWindowEx failed for the STA thread's message-only window.");
            }
            return new MessageWindow(className, module, handle);
        }

        public void Dispose()
        {
            DestroyWindow(Handle);
            UnregisterClass(_className, _module);
            Marshal.FreeHGlobal(_className);
        }
    }

    private unsafe void Loop(nint wakeHandle)
    {
        var handles = stackalloc nint[1];
        handles[0] = wakeHandle;
        while (true)
        {
            while (!_stopping && _queue.TryDequeue(out var item))
                item.Run();
            if (_stopping)
                return;

            var result = MsgWaitForMultipleObjectsEx(1, handles, Infinite, QsAllInput, MwmoInputAvailable);
            if (result == WaitObject0 + 1)
                PumpMessages();
            else if (result == WaitFailed)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "MsgWaitForMultipleObjectsEx failed on the STA thread.");
        }
    }

    /// <summary>Dispatches every message in the queue. A stray WM_QUIT is dropped: this loop ends only through <see cref="Dispose"/>.</summary>
    private static void PumpMessages()
    {
        while (PeekMessage(out var msg, 0, 0, 0, PmRemove))
        {
            if (msg.Message == WmQuit)
                continue;
            TranslateMessage(in msg);
            DispatchMessage(in msg);
        }
    }

    private void Abandon()
    {
        lock (_gate)
            _stopping = true;
        while (_queue.TryDequeue(out var item))
            item.Abandon(new ObjectDisposedException(nameof(StaRunner), "The STA thread stopped before this work ran."));
    }

    private abstract class WorkItem
    {
        public abstract void Run();

        public abstract void Abandon(Exception reason);
    }

    private sealed class WorkItem<T>(Func<T> work) : WorkItem
    {
        private readonly TaskCompletionSource<T> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Task => _result.Task;

        public override void Run()
        {
            try
            {
                _result.TrySetResult(work());
            }
#pragma warning disable CA1031 // The exception is the task's result.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _result.TrySetException(ex);
            }
        }

        public override void Abandon(Exception reason) => _result.TrySetException(reason);
    }
}
