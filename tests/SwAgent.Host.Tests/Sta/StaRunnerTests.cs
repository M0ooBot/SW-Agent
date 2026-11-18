using System.Runtime.InteropServices;
using SwAgent.Host.Interop;
using SwAgent.Host.Sta;
using Xunit;

namespace SwAgent.Host.Tests.Sta;

/// <summary>The worker's STA thread: one thread, in order, a real message pump, the message filter registered (SPEC/01 §4).</summary>
public sealed class StaRunnerTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private readonly ComMessageFilter _filter = new();
    private readonly StaRunner _sta;

    public StaRunnerTests() => _sta = new StaRunner("test STA", _filter);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Work_runs_on_one_sta_thread_in_the_order_it_was_queued()
    {
        var order = new List<int>();
        var threads = new HashSet<int>();
        var tasks = Enumerable.Range(0, 50).Select(i => _sta.RunAsync(() =>
        {
            order.Add(i);
            threads.Add(Environment.CurrentManagedThreadId);
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
        })).ToList();
        await Task.WhenAll(tasks).WaitAsync(Generous, Ct);

        Assert.Equal(Enumerable.Range(0, 50), order);
        Assert.Single(threads);
        Assert.NotEqual(Environment.CurrentManagedThreadId, threads.Single());
    }

    [Fact]
    public async Task Results_and_exceptions_come_back_to_the_caller()
    {
        Assert.Equal(7, await _sta.RunAsync(() => 7).WaitAsync(Generous, Ct));
        var ex = await Assert.ThrowsAsync<FormatException>(() => _sta.RunAsync<int>(() => throw new FormatException("boom")));
        Assert.Equal("boom", ex.Message);
        Assert.Equal(8, await _sta.RunAsync(() => 8).WaitAsync(Generous, Ct)); // the thread survives a throw
    }

    [Fact]
    public async Task Work_queued_from_the_sta_thread_itself_runs_inline()
    {
        var inner = await _sta.RunAsync(() =>
        {
            var nested = _sta.RunAsync(() => Environment.CurrentManagedThreadId);
            Assert.True(nested.IsCompleted);
            return nested.Result == Environment.CurrentManagedThreadId;
        }).WaitAsync(Generous, Ct);
        Assert.True(inner);
    }

    [Fact]
    public async Task Window_messages_are_dispatched_while_the_thread_waits_for_work()
    {
        // A message-only window on the STA thread; a message posted to it from here must reach its
        // window procedure on the STA thread with no work queued.
        var window = await _sta.RunAsync(() => new MessageWindow()).WaitAsync(Generous, Ct);
        Assert.True(MessageWindow.Post(window.Handle, MessageWindow.TestMessage));

        var dispatchedOn = await window.Received.Task.WaitAsync(Generous, Ct);
        Assert.Equal(await _sta.RunAsync(() => Environment.CurrentManagedThreadId).WaitAsync(Generous, Ct), dispatchedOn);
        await _sta.RunAsync(window.Destroy).WaitAsync(Generous, Ct);
    }

    [Fact]
    public async Task The_message_filter_is_registered_on_the_sta_thread()
    {
        var registered = await _sta.RunAsync(() =>
        {
            // Swap in nothing to read what is registered, then put it straight back.
            Marshal.ThrowExceptionForHR(NativeMethods.CoRegisterMessageFilter(null, out var current));
            Marshal.ThrowExceptionForHR(NativeMethods.CoRegisterMessageFilter(current, out _));
            return current;
        }).WaitAsync(Generous, Ct);
        Assert.Same(_filter, registered);
    }

    [Fact]
    public async Task Stopping_fails_work_still_queued_and_refuses_new_work()
    {
        using var started = new ManualResetEventSlim(false);
        using var hold = new ManualResetEventSlim(false);
        var running = _sta.RunAsync(() =>
        {
            started.Set();
            return hold.Wait(Generous);
        });
        var queued = _sta.RunAsync(() => 1);
        Assert.True(started.Wait(Generous, Ct)); // the first item runs; only the second is still queued

        var stopping = Task.Run(_sta.Dispose, Ct);
        while (true)
        {
            // Wait until the runner refuses work: it is stopping, and the queued item can no longer run.
            try
            {
                _ = _sta.RunAsync(() => 0);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            await Task.Delay(10, Ct);
        }
        hold.Set();
        await stopping.WaitAsync(Generous, Ct);

        Assert.True(await running.WaitAsync(Generous, Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
        Assert.Throws<ObjectDisposedException>(() => { _ = _sta.RunAsync(() => 2); });
    }

    public void Dispose() => _sta.Dispose();

    /// <summary>A message-only window whose procedure records the thread a test message arrived on.</summary>
    private sealed class MessageWindow
    {
        public const uint TestMessage = 0x8000 + 77; // WM_APP + 77
        private static readonly IntPtr HwndMessage = new(-3);
        private readonly WndProc _proc;
        private readonly string _class = "SwAgentTest_" + Guid.NewGuid().ToString("N");

        public MessageWindow()
        {
            _proc = Procedure;
            var wc = new WndClassEx
            {
                Size = (uint)Marshal.SizeOf<WndClassEx>(),
                Procedure = Marshal.GetFunctionPointerForDelegate(_proc),
                Instance = GetModuleHandle(null),
                ClassName = _class,
            };
            if (RegisterClassEx(ref wc) == 0)
                throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastPInvokeError()}).");
            Handle = CreateWindowEx(0, _class, _class, 0, 0, 0, 0, 0, HwndMessage, IntPtr.Zero, wc.Instance, IntPtr.Zero);
            if (Handle == IntPtr.Zero)
                throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastPInvokeError()}).");
        }

        private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        public IntPtr Handle { get; private set; }

        public TaskCompletionSource<int> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static bool Post(IntPtr hwnd, uint message) => PostMessage(hwnd, message, IntPtr.Zero, IntPtr.Zero);

        public void Destroy()
        {
            if (Handle != IntPtr.Zero)
                DestroyWindow(Handle);
            Handle = IntPtr.Zero;
            UnregisterClass(_class, GetModuleHandle(null));
        }

        private IntPtr Procedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (message == TestMessage)
            {
                Received.TrySetResult(Environment.CurrentManagedThreadId);
                return IntPtr.Zero;
            }
            return DefWindowProc(hwnd, message, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WndClassEx
        {
            public uint Size;
            public uint Style;
            public IntPtr Procedure;
            public int ClassExtra;
            public int WindowExtra;
            public IntPtr Instance;
            public IntPtr Icon;
            public IntPtr Cursor;
            public IntPtr Background;
            public string? MenuName;
            public string ClassName;
            public IntPtr SmallIcon;
        }

#pragma warning disable SYSLIB1054 // A test helper: built-in marshalling keeps the window class struct simple.
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern ushort RegisterClassEx(ref WndClassEx wc);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterClass(string className, IntPtr instance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetModuleHandle(string? moduleName);
#pragma warning restore SYSLIB1054
    }
}
