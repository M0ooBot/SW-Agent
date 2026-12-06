using System.Diagnostics;
using System.Runtime.InteropServices;
using SwAgent.Bridge.Watchdog;
using SwAgent.Win32.Windows;
using Xunit;

namespace SwAgent.Bridge.Tests.Watchdog;

/// <summary>
/// The real dialog inspector (SPEC/11 §14, review I8) over real windows: message boxes and task dialogs shown by a thread of
/// this test on a private desktop of its own (so nothing appears on the user's screen or takes the focus), read and pressed
/// by another thread on that desktop, as the acknowledger's thread is.
/// </summary>
[Collection(nameof(RealDialogTests))]
public sealed class Win32DialogInspectorTests : IDisposable
{
    private const string Toolbar = KnownDialogs.ToolbarInconsistentText;
    private const uint MbOk = 0x0;
    private const uint MbOkCancel = 0x1;
    private const int IdOk = 1;
    private const int IdCancel = 2;
    private readonly PrivateDesktop _desktop = PrivateDesktop.Create();

    public void Dispose() => _desktop.Dispose();

    [Fact]
    public async Task A_message_box_with_ok_alone_is_read_whole_and_pressed()
    {
        await using var box = TestDialog.MessageBox(_desktop, Toolbar, MbOk);
        var (controls, decision) = OnDesktop(inspector => { var c = ReadSettled(inspector, box.Hwnd); return (c, c is null ? null : KnownDialogs.Decide(c, owned: false)); });
        Assert.NotNull(controls);
        Assert.Equal((box.Caption, Toolbar), (controls!.Title, controls.Text));
        Assert.Equal([new DialogButton("OK", true)], controls.Buttons);
        Assert.Empty(controls.Inputs);
        Assert.Equal("OK", decision!.Press);
        Assert.Equal(IdOk, await PressOnce(box, controls));
    }

    [Fact]
    public async Task A_message_box_with_ok_and_cancel_is_never_pressed()
    {
        await using var box = TestDialog.MessageBox(_desktop, Toolbar, MbOkCancel);
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        Assert.Equal(["OK", "Cancel"], controls.Buttons.Select(b => b.Name));
        Assert.False(KnownDialogs.Decide(controls, owned: true).Acknowledge);
        await AssertRefused(box, controls); // two shown, enabled push buttons
    }

    [Fact]
    public async Task A_disabled_ok_is_an_incomplete_read_and_is_not_pressed()
    {
        await using var box = TestDialog.MessageBox(_desktop, Toolbar, MbOk);
        TestDialog.Native.EnableWindow(box.Button("OK"), false);
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        Assert.Equal([new DialogButton("OK", false)], controls.Buttons);
        Assert.False(controls.Complete);
        Assert.False(KnownDialogs.Decide(controls, owned: false).Acknowledge);
        await AssertRefused(box, controls);
    }

    [Fact]
    public async Task A_hidden_cancel_still_counts()
    {
        await using var box = TestDialog.MessageBox(_desktop, Toolbar, MbOkCancel);
        TestDialog.Native.ShowWindow(box.Button("Cancel"), 0);
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        Assert.Contains(controls.Buttons, b => b.Name == "Cancel");
        Assert.False(KnownDialogs.Decide(controls, owned: false).Acknowledge);
        Assert.False(box.Answer.IsCompleted);
    }

    [Fact]
    public async Task An_owner_drawn_ok_is_not_a_plain_push_button_and_is_not_pressed()
    {
        await using var box = TestDialog.MessageBox(_desktop, Toolbar, MbOk);
        var ok = box.Button("OK");
        TestDialog.Native.SetWindowLongPtr(ok, -16, (TestDialog.Native.GetWindowLongPtr(ok, -16) & ~0xF) | 0xB); // BS_OWNERDRAW
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        Assert.NotEmpty(controls.Inputs);
        Assert.False(KnownDialogs.Decide(controls, owned: false).Acknowledge);
        await AssertRefused(box, controls);
    }

    [Fact]
    public async Task A_task_dialog_with_ok_alone_is_read_whole_and_pressed()
    {
        await using var box = TestDialog.TaskDialog(_desktop, Toolbar);
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd));
        Assert.NotNull(controls);
        Assert.Equal(Toolbar, controls!.Text);
        Assert.Equal([new DialogButton("OK", true)], controls.Buttons);
        Assert.Empty(controls.Inputs);
        Assert.True(KnownDialogs.Decide(controls, owned: false).Acknowledge);
        Assert.Equal(IdOk, await PressOnce(box, controls));
    }

    [Theory]
    [InlineData("verification", "check box")]
    [InlineData("radio", "radio button")]
    [InlineData("hyperlink", "link")]
    public async Task A_task_dialog_with_another_control_shows_it_as_an_input_and_is_never_answered(string kind, string input)
    {
        await using var box = TestDialog.TaskDialog(_desktop, Toolbar, kind);
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        Assert.Contains(input, controls.Inputs);
        Assert.False(KnownDialogs.Decide(controls, owned: true).Acknowledge);
        await AssertRefused(box, controls);
    }

    [Fact]
    public async Task A_task_dialog_with_ok_and_cancel_is_never_pressed()
    {
        await using var box = TestDialog.TaskDialog(_desktop, Toolbar, "ok-cancel");
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        Assert.Equal(["OK", "Cancel"], controls.Buttons.Select(b => b.Name));
        Assert.False(KnownDialogs.Decide(controls, owned: true).Acknowledge);
        await AssertRefused(box, controls);
    }

    // A task dialog's own button labelled OK whose id is not IDOK (1) is never pressed: the id sent is pinned to IDOK.
    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(100)]
    public async Task A_task_dialog_button_labelled_ok_with_another_id_is_never_pressed(int id)
    {
        await using var box = TestDialog.TaskDialog(_desktop, Toolbar, "custom-" + id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        // comctl32 keeps an own button's Win32 Button hidden; shown here, so the press gets as far as the button's id.
        var ok = box.TaskDialogButton("OK");
        if (!TestDialog.Native.IsWindowVisible(ok))
            OnDesktop(_ => TestDialog.Native.ShowWindow(ok, 8)); // SW_SHOWNA
        Assert.True(TestDialog.Native.IsWindowVisible(ok));
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        Assert.Equal("OK", Assert.Single(controls.Buttons).Name);
        var press = await AssertRefused(box, controls);
        Assert.Contains("with id 1", press.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CommandButton_1", 1)]
    [InlineData("CommandButton_2", 2)]
    [InlineData("CommandButton_100", 100)]
    [InlineData("CommandButton_0", null)]
    [InlineData("CommandButton_-1", null)]
    [InlineData("CommandButton_", null)]
    [InlineData("CommandButton_1x", null)]
    [InlineData("RadioButton_1", null)]
    [InlineData(null, null)]
    public void A_task_dialog_button_id_is_read_from_its_automation_id_only_when_it_is_a_positive_number(string? automationId, int? id) =>
        Assert.Equal(id, Win32DialogInspector.CommandButtonId(automationId));

    [Fact]
    public async Task An_ok_button_that_is_not_the_dialogs_own_child_is_never_pressed()
    {
        await using var box = TestDialog.Nested(_desktop, Toolbar);
        var ok = TestDialog.Native.FindWindowExW(TestDialog.Native.FindWindowExW(box.Hwnd, 0, "Static", "")!, 0, "Button", null);
        Assert.NotEqual(0, ok); // OK, with IDOK, inside a container in the dialog, not a child of the dialog itself
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        Assert.True(controls.Complete, $"{controls}");
        Assert.Equal("OK", Assert.Single(controls.Buttons).Name);
        var press = await AssertRefused(box, controls);
        Assert.Contains("with id 1", press.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_press_leaves_the_desktops_foreground_and_active_window_as_they_were()
    {
        await using var box = TestDialog.TaskDialog(_desktop, Toolbar);
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        var before = OnDesktop(_ => TestDialog.Native.GetForegroundWindow());
        Assert.Equal(IdOk, await PressOnce(box, controls));
        Assert.Equal(before, OnDesktop(_ => TestDialog.Native.GetForegroundWindow()));
    }

    [Fact]
    public async Task A_task_dialog_with_a_command_link_is_never_answered()
    {
        await using var box = TestDialog.TaskDialog(_desktop, Toolbar, "command-link");
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        Assert.False(KnownDialogs.Decide(controls, owned: true).Acknowledge);
        Assert.True(controls.Buttons.Count > 1 || controls.Inputs.Count > 0, $"{string.Join(", ", controls.Buttons)}; {string.Join(", ", controls.Inputs)}");
        await AssertRefused(box, controls);
    }

    [Fact]
    public async Task A_dialog_whose_content_changed_since_the_decision_is_not_pressed()
    {
        await using var box = TestDialog.MessageBox(_desktop, Toolbar, MbOk);
        var controls = OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))!;
        var other = controls with { Text = "Another page" };
        await AssertRefused(box, other);
    }

    [Fact]
    public async Task The_acknowledger_on_a_private_desktop_answers_a_known_message_there_as_a_study_slots_does()
    {
        await using var box = TestDialog.MessageBox(_desktop, Toolbar, MbOk);
        using var acknowledger = new DialogAcknowledger(new Win32DialogInspector(), TimeProvider.System, new Support.MemoryLog(), _desktop);
        var done = new TaskCompletionSource<DialogAcknowledgement>(TaskCreationOptions.RunContinuationsAsynchronously);
        acknowledger.Done += d => done.TrySetResult(d);
        acknowledger.Consider(new SeenDialog(box.Hwnd, box.Caption, null, DateTimeOffset.UtcNow), Environment.ProcessId, DateTimeOffset.UtcNow, owned: true, starting: true);
        var outcome = await done.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.True(outcome.Acknowledged, outcome.Reason);
        Assert.Equal(IdOk, await box.Answer.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    // A press shares nothing with any other press: UI Automation's Invoke on a Win32 button, which the inspector used
    // before, registers a hotkey for the window station to bring the dialog forward, so a press that ran while another
    // ran, in this process or another (parallel test runs), failed with "Hot key is already registered" or left the
    // dialog open. Each dialog here closes on its one press.
    [Fact]
    public async Task Dialogs_pressed_at_the_same_time_all_close_on_their_first_press()
    {
        var boxes = new List<TestDialog>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                boxes.Add(TestDialog.MessageBox(_desktop, Toolbar, MbOk));
                boxes.Add(TestDialog.TaskDialog(_desktop, Toolbar));
            }
            var reads = boxes.Select(box => OnDesktop(inspector => ReadSettled(inspector, box.Hwnd))).ToList();
            Assert.All(reads, read => Assert.True(read is { Complete: true }));
            var outcomes = new string[boxes.Count];
            using var go = new ManualResetEventSlim();
            var threads = boxes.Select((box, i) => new Thread(() =>
            {
                try
                {
                    _desktop.AttachCurrentThread();
                    var inspector = new Win32DialogInspector();
                    go.Wait();
                    var press = inspector.Press(box.Hwnd, reads[i]!, "OK");
                    outcomes[i] = press.Result == PressResult.Delivered ? "pressed" : $"{press.Result}: {press.Detail}";
                }
                catch (Exception ex)
                {
                    outcomes[i] = ex.GetType().Name + ": " + ex.Message;
                }
            }) { IsBackground = true, Name = "test press " + i }).ToList();
            threads.ForEach(t => { t.SetApartmentState(ApartmentState.MTA); t.Start(); });
            go.Set();
            Assert.All(threads, t => Assert.True(t.Join(TimeSpan.FromSeconds(30)), "a press did not finish"));
            Assert.All(outcomes, outcome => Assert.Equal("pressed", outcome));
            foreach (var box in boxes)
                Assert.Equal(IdOk, await box.Answer.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            foreach (var box in boxes)
                await box.DisposeAsync();
        }
    }

    // A dialog lays out its text after it appears, later on a loaded machine: read it until the read is complete, for up
    // to 10 s, as the acknowledger retries an incomplete read (DESIGN §7.3).
    private static DialogControls? ReadSettled(Win32DialogInspector inspector, nint hwnd)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var controls = inspector.Inspect(hwnd);
            if (controls is { Complete: true } || clock.Elapsed > TimeSpan.FromSeconds(10))
                return controls;
            Thread.Sleep(100);
        }
    }

    // Presses OK once: the press must be delivered and the dialog closed by it, within 5 s; a press that needed a second
    // try fails the test. Never waits unbounded: a dialog that stays open fails the test instead of holding the whole run.
    private async Task<int> PressOnce(TestDialog box, DialogControls controls)
    {
        var press = OnDesktop(inspector => inspector.Press(box.Hwnd, controls, "OK"));
        Assert.True(press.Result == PressResult.Delivered, $"{press.Result}: {press.Detail}; {box.State()}");
        return await box.Answer.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    // The press is refused and sends nothing: the dialog is still unanswered a moment later.
    private async Task<DialogPress> AssertRefused(TestDialog box, DialogControls controls)
    {
        var press = OnDesktop(inspector => inspector.Press(box.Hwnd, controls, "OK"));
        Assert.True(press.Result == PressResult.Refused, $"{press.Result}: {press.Detail}");
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        Assert.False(box.Answer.IsCompleted, "the dialog was answered");
        return press;
    }

    // Runs on a thread of its own on the test's desktop, as the acknowledger's thread runs on the study slot's desktop.
    private T OnDesktop<T>(Func<Win32DialogInspector, T> work)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                _desktop.AttachCurrentThread();
                result = work(new Win32DialogInspector());
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }) { IsBackground = true, Name = "test inspector" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "the inspector thread did not finish");
        if (failure is not null)
            throw new InvalidOperationException("The inspector failed.", failure);
        return result;
    }
}

/// <summary>
/// The tests that show real dialogs and time how they are answered (a press has 1 s to be handled, a dialog 5 s to close):
/// they run alone, after the parallel tests, so the rest of the suite's load does not stretch those times.
/// </summary>
[CollectionDefinition(nameof(RealDialogTests), DisableParallelization = true)]
public sealed class RealDialogTests;

/// <summary>A message box or task dialog a test thread shows on a private desktop, found by its unique caption.</summary>
internal sealed partial class TestDialog : IAsyncDisposable
{
    private readonly Thread _thread;
    private readonly TaskCompletionSource<int> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The clicks that close the dialog when a test is done with it, as its own buttons would: Cancel first, then OK, then
    // a task dialog's own buttons.
    private readonly IReadOnlyList<(uint Message, nint Id)> _closers;

    private TestDialog(PrivateDesktop desktop, Func<string, int> show, IReadOnlyList<(uint Message, nint Id)> closers)
    {
        _closers = closers;
        Caption = "SOLIDWORKS test " + Guid.NewGuid().ToString("N")[..8];
        _thread = new Thread(() =>
        {
            try
            {
                desktop.AttachCurrentThread();
                // No IME (and so no text services) on this thread, before it makes its first window: with them, a dialog
                // thread shown after the rest of the Bridge suite had run in this process blocked, not pumping, while its
                // dialog was made or closed (shown hidden with no buttons yet, or hidden but never ended), and the test
                // failed with "the task dialog has no button OK", "the dialog is gone" or a dialog that could not be closed.
                // The dialogs read here have no text input.
                Native.ImmDisableIME(0); // 0: the calling thread
                _answer.TrySetResult(show(Caption));
            }
            catch (Exception ex)
            {
                _answer.TrySetException(ex);
            }
        }) { IsBackground = true, Name = "test dialog" };
        _thread.SetApartmentState(ApartmentState.MTA); // an STA's COM window would keep the thread off the private desktop
        _thread.Start();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (Hwnd == 0)
        {
            if (_answer.Task.IsCompleted)
                _answer.Task.GetAwaiter().GetResult(); // it failed: say why
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), "the test dialog did not appear");
            Thread.Sleep(50);
            Hwnd = desktop.Windows().FirstOrDefault(w => w.Pid == Environment.ProcessId && w.ClassName == "#32770" && WindowSnapshot.Caption(w.Hwnd) == Caption).Hwnd;
        }
        // A dialog is created hidden and shown once it has made its controls; a task dialog makes its DirectUI buttons
        // first, later on a loaded machine (seen in the full Bridge suite under load: shown 700 ms after it appeared, when
        // these tests waited a fixed 300 ms and so read, pressed or handed the acknowledger a dialog not shown yet, with no
        // button yet). Until it is shown with its buttons; reading its text is ReadSettled's part.
        while (!(Native.IsWindowVisible(Hwnd) && HasButtons()))
        {
            if (_answer.Task.IsCompleted)
                _answer.Task.GetAwaiter().GetResult();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "the test dialog was not shown with its buttons within 30 s; " + State());
            Thread.Sleep(20);
        }
    }

    // A Win32 Button anywhere in the dialog: a child of a classic dialog, in a CtrlNotifySink of a task dialog's
    // DirectUIHWND, or in a container.
    private bool HasButtons()
    {
        static bool Under(nint parent, int depth)
        {
            if (Native.FindWindowExW(parent, 0, "Button", null) != 0)
                return true;
            for (var child = Native.FindWindowExW(parent, 0, null, null); child != 0 && depth < 3; child = Native.FindWindowExW(parent, child, null, null))
            {
                if (Under(child, depth + 1))
                    return true;
            }
            return false;
        }
        return Under(Hwnd, 0);
    }

    public string Caption { get; }

    public nint Hwnd { get; }

    /// <summary>The button the dialog returned when it closed.</summary>
    public Task<int> Answer => _answer.Task;

    public static TestDialog MessageBox(PrivateDesktop desktop, string text, uint type) =>
        new(desktop, caption => Native.MessageBoxW(0, text, caption, type), [(WmCommand, IdCancelButton), (WmCommand, IdOkButton)]);

    /// <summary>
    /// A task dialog with OK, and the extra control named: verification, radio, hyperlink or command-link; or with OK and
    /// Cancel (ok-cancel); or with no common button but one own button labelled OK whose id is given (custom-&lt;id&gt;).
    /// </summary>
    public static TestDialog TaskDialog(PrivateDesktop desktop, string text, string? extra = null) =>
        new(desktop, caption => ShowTaskDialog(caption, text, extra),
            [(TdmClickButton, IdCancelButton), (TdmClickButton, IdOkButton), (TdmClickButton, CommandLinkId),
             .. extra is not null && extra.StartsWith("custom-", StringComparison.Ordinal) ? [(TdmClickButton, (nint)int.Parse(extra["custom-".Length..], System.Globalization.CultureInfo.InvariantCulture))] : Array.Empty<(uint, nint)>()]);

    /// <summary>A classic dialog with a text and one OK (IDOK) that sits inside a container window, not under the dialog.</summary>
    public static TestDialog Nested(PrivateDesktop desktop, string text) =>
        new(desktop, caption => ShowNested(caption, text), [(WmCommand, IdCancelButton)]);

    private const uint WmCommand = 0x0111;
    private const uint TdmClickButton = 0x0466;
    private const int IdOkButton = 1;
    private const int IdCancelButton = 2;
    private const int CommandLinkId = 201;

    /// <summary>A child Button of the dialog by its label.</summary>
    public nint Button(string label)
    {
        nint found = 0;
        for (var child = Native.FindWindowExW(Hwnd, 0, "Button", null); child != 0; child = Native.FindWindowExW(Hwnd, child, "Button", null))
        {
            if (WindowSnapshot.Caption(child).Replace("&", "", StringComparison.Ordinal) == label)
                found = child;
        }
        Assert.NotEqual(0, found);
        return found;
    }

    /// <summary>A task dialog's Win32 Button by its label: in a CtrlNotifySink of its DirectUIHWND.</summary>
    /// <remarks>comctl32 can create the buttons after the dialog window: on a busy machine, wait for them.</remarks>
    public nint TaskDialogButton(string label)
    {
        var limit = Stopwatch.StartNew();
        do
        {
            var host = Native.FindWindowExW(Hwnd, 0, "DirectUIHWND", null);
            for (var sink = Native.FindWindowExW(host, 0, "CtrlNotifySink", null); sink != 0; sink = Native.FindWindowExW(host, sink, "CtrlNotifySink", null))
            {
                for (var child = Native.FindWindowExW(sink, 0, "Button", null); child != 0; child = Native.FindWindowExW(sink, child, "Button", null))
                {
                    if (WindowSnapshot.Caption(child).Replace("&", "", StringComparison.Ordinal) == label)
                        return child;
                }
            }
            Thread.Sleep(20);
        }
        while (limit.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Fail("the task dialog has no button " + label + "; " + State());
        return 0;
    }

    /// <summary>The window's state and child windows, for a failure message.</summary>
    public string State()
    {
        var answers = Native.SendMessageTimeoutW(Hwnd, 0, 0, 0, 0x2, 500, out _) != 0; // WM_NULL, SMTO_ABORTIFHUNG: is its thread pumping

        var dialogThread = Native.GetWindowThreadProcessId(Hwnd, out _);
        var tree = new System.Text.StringBuilder();
        void Dump(nint parent, int depth)
        {
            for (var child = Native.FindWindowExW(parent, 0, null, null); child != 0 && depth < 4; child = Native.FindWindowExW(parent, child, null, null))
            {
                var name = new char[64];
                var n = GetClassNameW(child, name, 64);
                tree.Append(System.Globalization.CultureInfo.InvariantCulture, $" {new string('>', depth + 1)}{new string(name, 0, n)}'{WindowSnapshot.Caption(child)}'{(Native.IsWindowVisible(child) ? "" : "(hidden)")}");
                Dump(child, depth + 1);
            }
        }
        Dump(Hwnd, 0);
        var answer = _answer.Task.IsCompletedSuccessfully ? _answer.Task.Result.ToString(System.Globalization.CultureInfo.InvariantCulture) : _answer.Task.IsFaulted ? _answer.Task.Exception!.InnerException!.Message : "none";
        return $"dialog thread {dialogThread} answers WM_NULL={answers}; window 0x{Hwnd:X} isWindow={Native.IsWindow(Hwnd)} visible={Native.IsWindowVisible(Hwnd)} answer={answer} age={_age.ElapsedMilliseconds} ms tree:{tree}";
    }

    private readonly System.Diagnostics.Stopwatch _age = System.Diagnostics.Stopwatch.StartNew();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, char[] name, int length);

    public async ValueTask DisposeAsync()
    {
        if (!_answer.Task.IsCompleted && Native.IsWindow(Hwnd))
        {
            // A test may have disabled or hidden a button: enable and show the dialog's buttons again, then click them through
            // the dialog. Never EndDialog from here: called from a thread other than the dialog's, it hung the whole run (seen
            // in the full Bridge suite, from a pool thread).
            for (var child = Native.FindWindowExW(Hwnd, 0, "Button", null); child != 0; child = Native.FindWindowExW(Hwnd, child, "Button", null))
            {
                Native.EnableWindow(child, true);
                Native.ShowWindow(child, 8); // SW_SHOWNA
            }
            foreach (var (message, id) in _closers)
                Native.PostMessageW(Hwnd, message, id, 0);
        }
        await Task.WhenAny(_answer.Task, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
        Assert.True(_answer.Task.IsCompleted, "the test dialog could not be closed; " + State());
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    private static unsafe int ShowNested(string caption, string text)
    {
        // DLGTEMPLATE: style, extended style, no items, position and size in dialog units, no menu, the default class, the
        // caption; the controls are made in WM_INITDIALOG, on this thread.
        var template = new List<byte>();
        void U32(uint v) => template.AddRange(BitConverter.GetBytes(v));
        void U16(ushort v) => template.AddRange(BitConverter.GetBytes(v));
        U32(0x80C80080); // WS_POPUP | WS_CAPTION | WS_SYSMENU | DS_MODALFRAME
        U32(0);
        U16(0);
        U16(10);
        U16(10);
        U16(220);
        U16(80);
        U16(0);
        U16(0);
        foreach (var c in caption)
            U16(c);
        U16(0);
        var memory = Marshal.AllocHGlobal(template.Count);
        var textMemory = Marshal.StringToHGlobalUni(text);
        try
        {
            Marshal.Copy([.. template], 0, memory, template.Count);
            return (int)Native.DialogBoxIndirectParamW(0, memory, 0, &NestedProc, textMemory);
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
            Marshal.FreeHGlobal(textMemory);
        }
    }

    [UnmanagedCallersOnly]
    private static nint NestedProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        const uint WsChildVisible = 0x40000000 | 0x10000000;
        switch (message)
        {
            case 0x0110: // WM_INITDIALOG
                Native.CreateWindowExW(0, "STATIC", Marshal.PtrToStringUni(lParam)!, WsChildVisible, 10, 10, 400, 20, hwnd, 0xFFFF, 0, 0);
                var container = Native.CreateWindowExW(0, "STATIC", "", WsChildVisible, 10, 40, 120, 40, hwnd, 0, 0, 0);
                Native.CreateWindowExW(0, "BUTTON", "OK", WsChildVisible, 0, 0, 80, 26, container, IdOkButton, 0, 0); // BS_PUSHBUTTON
                return 1;
            case 0x0111: // WM_COMMAND: OK or Cancel ends it, as a dialog's own procedure does
                if ((wParam & 0xFFFF) is IdOkButton or IdCancelButton)
                    Native.EndDialog(hwnd, wParam & 0xFFFF);
                return 1;
            case 0x0010: // WM_CLOSE
                Native.EndDialog(hwnd, IdCancelButton);
                return 1;
            default:
                return 0;
        }
    }

    private static unsafe int ShowTaskDialog(string caption, string text, string? extra)
    {
        // TaskDialogIndirect is in comctl32 6, which this test process does not load by default: through an activation
        // context naming it.
        var manifest = Path.Combine(Path.GetTempPath(), "swagent-comctl6-" + Environment.ProcessId + "-" + Environment.CurrentManagedThreadId + ".manifest");
        File.WriteAllText(manifest, """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
              <dependency><dependentAssembly>
                <assemblyIdentity type="win32" name="Microsoft.Windows.Common-Controls" version="6.0.0.0" processorArchitecture="*" publicKeyToken="6595b64144ccf1df" language="*"/>
              </dependentAssembly></dependency>
            </assembly>
            """);
        var context = new Native.ActCtx { Size = Marshal.SizeOf<Native.ActCtx>(), Source = manifest };
        nint handle;
        try
        {
            handle = Native.CreateActCtxW(ref context); // reads the manifest now: it is not needed after
        }
        finally
        {
            File.Delete(manifest);
        }
        Assert.NotEqual(-1, handle);
        Assert.True(Native.ActivateActCtx(handle, out var cookie));
        var strings = new List<nint>();
        nint S(string? s)
        {
            if (s is null)
                return 0;
            var p = Marshal.StringToHGlobalUni(s);
            strings.Add(p);
            return p;
        }
        try
        {
            var module = Native.LoadLibraryW("comctl32.dll");
            var entry = NativeLibrary.GetExport(module, "TaskDialogIndirect");
            Assert.NotEqual(0, entry);
            var radios = stackalloc Native.TaskDialogButton[2];
            radios[0] = new Native.TaskDialogButton { Id = 101, Text = S("First choice") };
            radios[1] = new Native.TaskDialogButton { Id = 102, Text = S("Second choice") };
            var custom = extra is not null && extra.StartsWith("custom-", StringComparison.Ordinal);
            var links = stackalloc Native.TaskDialogButton[1];
            links[0] = custom
                ? new Native.TaskDialogButton { Id = int.Parse(extra!["custom-".Length..], System.Globalization.CultureInfo.InvariantCulture), Text = S("OK") }
                : new Native.TaskDialogButton { Id = CommandLinkId, Text = S("Do something else") };
            var config = new Native.TaskDialogConfig
            {
                Size = (uint)sizeof(Native.TaskDialogConfig),
                Flags = extra switch { "hyperlink" => 0x1, "command-link" => 0x10, _ => 0 }, // TDF_ENABLE_HYPERLINKS, TDF_USE_COMMAND_LINKS
                CommonButtons = custom ? 0 : extra == "ok-cancel" ? 0x9 : 0x1, // TDCBF_OK_BUTTON, TDCBF_CANCEL_BUTTON
                WindowTitle = S(caption),
                Content = S(extra == "hyperlink" ? text + " <a href=\"x\">More</a>" : text),
                VerificationText = extra == "verification" ? S("Do not show again") : 0,
                RadioButtonCount = extra == "radio" ? 2u : 0u,
                RadioButtons = extra == "radio" ? (nint)radios : 0,
                ButtonCount = extra == "command-link" || custom ? 1u : 0u,
                Buttons = extra == "command-link" || custom ? (nint)links : 0,
            };
            int button, radio, verified;
            var hr = ((delegate* unmanaged<Native.TaskDialogConfig*, int*, int*, int*, int>)entry)(&config, &button, &radio, &verified);
            Assert.Equal(0, hr);
            return button;
        }
        finally
        {
            foreach (var s in strings)
                Marshal.FreeHGlobal(s);
            Native.DeactivateActCtx(0, cookie);
            Native.ReleaseActCtx(handle);
        }
    }

    internal static partial class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct ActCtx
        {
            public int Size;
            public uint Flags;
            public string Source;
            public ushort ProcessorArchitecture;
            public ushort LangId;
            public string? AssemblyDirectory;
            public string? ResourceName;
            public string? ApplicationName;
            public nint Module;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct TaskDialogButton
        {
            public int Id;
            public nint Text;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct TaskDialogConfig
        {
            public uint Size;
            public nint Parent;
            public nint Instance;
            public int Flags;
            public int CommonButtons;
            public nint WindowTitle;
            public nint MainIcon;
            public nint MainInstruction;
            public nint Content;
            public uint ButtonCount;
            public nint Buttons;
            public int DefaultButton;
            public uint RadioButtonCount;
            public nint RadioButtons;
            public int DefaultRadioButton;
            public nint VerificationText;
            public nint ExpandedInformation;
            public nint ExpandedControlText;
            public nint CollapsedControlText;
            public nint FooterIcon;
            public nint Footer;
            public nint Callback;
            public nint CallbackData;
            public uint Width;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int MessageBoxW(nint owner, string text, string caption, uint type);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern nint FindWindowExW(nint parent, nint after, string? className, string? title);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnableWindow(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ShowWindow(nint hwnd, int command);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern nint GetWindowLongPtr(nint hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindow(nint hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern unsafe nint DialogBoxIndirectParamW(nint instance, nint template, nint owner, delegate* unmanaged<nint, uint, nint, nint, nint> dialogProc, nint initParam);

        // Only on the dialog's own thread (its procedure): from another thread it hung the whole run.
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EndDialog(nint hwnd, nint result);

        [DllImport("user32.dll")]
        public static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

        [DllImport("imm32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ImmDisableIME(uint thread);

        [DllImport("user32.dll")]
        public static extern nint SendMessageTimeoutW(nint hwnd, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(nint hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);


        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern nint CreateActCtxW(ref ActCtx context);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ActivateActCtx(nint context, out nint cookie);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeactivateActCtx(uint flags, nint cookie);

        [DllImport("kernel32.dll")]
        public static extern void ReleaseActCtx(nint context);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern nint LoadLibraryW(string name);
    }
}
