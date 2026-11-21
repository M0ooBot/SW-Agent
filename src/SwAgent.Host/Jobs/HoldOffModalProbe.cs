#if HOLD_OFF_PROBE && LIVE_PART_WRITE_CANDIDATE
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Windows;
using static SwAgent.Host.Jobs.FrameInputNative;

namespace SwAgent.Host.Jobs;

/// <summary>Measures the product input hold while a disposable SolidWorks STA call displays its own modal.</summary>
internal static class HoldOffModalProbe
{
    private const int ShowMaximized = 3;
    private const uint Close = 0x0010;
    private const int DwmCloaked = 14;

    internal static JsonObject Run(ISldWorks app, string path, Func<JsonObject> sample, int witnessPid, bool autoClose,
        RunMessage run, Action<IpcMessage> send, CancellationToken releaseInput, CancellationToken cancel)
    {
        var pid = app.GetProcessID();
        var frame = LiveStepInputHold.ReadFrame(app);
        var foreground = GetForegroundWindow();
        if (frame == 0 || GetWindowThreadProcessId(frame, out var framePid) == 0 || framePid != pid ||
            foreground == 0 || GetWindowThreadProcessId(foreground, out var witness) == 0 || witness != witnessPid ||
            witness == framePid || !IsWindowVisible(foreground) || IsIconic(foreground) ||
            new Win32DialogDetector().FindModal(pid) is not null)
            throw new IOException("The disposable frame or expected foreground witness is unavailable.");
        using var ui = new Documents.UiDocumentScope();
        if (ui.Inventory(app) is not [var originalDocument] || ui.Active(app) != originalDocument ||
            !string.Equals(originalDocument.Path, path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The exact disposable fixture must be the sole active model.");
        var before = sample();
        var file = Documents.FileFingerprint.Read(path);
        var original = Placement(frame);
        var maximize = original with { ShowCommand = ShowMaximized };
        var label = $"SW-Agent modal focus probe {Guid.NewGuid():N}";
        var foregroundBeforeShow = foreground.ToInt64();
        var maximized = false;
        var removed = false;
        var placementRestored = false;
        var result = 0;
        Survey? evidence = null;
        using var hold = LiveStepInputHold.Create(app, pid, run, TimeSpan.FromSeconds(45), send);
        using var cancelled = cancel.Register(() => hold.Release("cancelled"));
        using var release = releaseInput.Register(() => hold.Release("release-input"));
        try
        {
            cancel.ThrowIfCancellationRequested();
            if (!SetWindowPlacement(frame, in maximize))
                throw new IOException("Could not maximize the exact disposable frame.");
            maximized = Placement(frame).ShowCommand == ShowMaximized;
            if (GetForegroundWindow() != foreground)
                _ = SetForegroundWindow(foreground);
            if (!maximized || GetForegroundWindow() != foreground)
                throw new IOException("The disposable frame is not maximized behind the expected foreground witness.");
            hold.Start();
            if (hold.Failure is not null || hold.ProbeShield == 0)
                throw new IOException("The product input hold did not start.");
            var beforeModal = GetForegroundWindow();
            if (beforeModal != foreground)
                throw new IOException("Foreground changed before the probe modal was raised.");
            var survey = Task.Run(() => Observe(pid, frame, foreground, hold, label, autoClose));
            result = app.SendMsgToUser2(label, (int)swMessageBoxIcon_e.swMbInformation,
                (int)swMessageBoxBtn_e.swMbOk);
            evidence = survey.GetAwaiter().GetResult();
        }
        finally
        {
            hold.Dispose();
            removed = hold.RemovalError is null && !IsWindow(hold.ProbeShield);
            var stillOwned = GetWindowThreadProcessId(frame, out var currentPid) != 0 && currentPid == framePid;
            if (stillOwned && Placement(frame).ShowCommand == ShowMaximized &&
                SetWindowPlacement(frame, in original))
            {
                var restored = Placement(frame);
                placementRestored = restored.ShowCommand == original.ShowCommand && restored.Normal.Equals(original.Normal);
            }
            var now = GetForegroundWindow();
            if (now == frame && IsWindow(foreground) && GetWindowThreadProcessId(foreground, out var stillWitness) != 0 &&
                stillWitness == witness)
                _ = SetForegroundWindow(foreground);
        }
        if (evidence is null || !removed || !placementRestored ||
            ui.Inventory(app) is not [var finalDocument] || finalDocument != originalDocument || ui.Active(app) != originalDocument ||
            !JsonNode.DeepEquals(before, sample()) || Documents.FileFingerprint.Read(path) != file)
            throw new IOException("The probe did not establish the modal, input hold removal, layout restoration and unchanged fixture.");

        return JsonSerializer.SerializeToNode(new
        {
            path, maximized, placementRestored, inputHoldRemoved = removed, result,
            originalShowCommand = original.ShowCommand, foregroundBeforeShow, foregroundAfter = GetForegroundWindow().ToInt64(),
            foregroundPreserved = evidence.Identified && evidence.Samples.All(point => point.Foreground == foregroundBeforeShow),
            sampleCount = evidence.Samples.Length,
            evidence = evidence.Samples.Take(4).Concat(evidence.Samples.Skip(Math.Max(4, evidence.Samples.Length - 4))),
            probeModalCloseRequested = evidence.CloseRequested,
            modalIdentified = evidence.Identified, modalCloseVerified = evidence.Identified &&
                !IsWindow((nint)evidence.Samples[0].Modal), before,
            savedSha256 = file.Sha256, savedIdentity = file.Identity,
        }, JsonSerializerOptions.Web)!.AsObject();
    }

    private static Survey Observe(int pid, nint frame, nint witness, FrameInputHold hold, string label, bool autoClose)
    {
        var clock = Stopwatch.StartNew();
        var foundAt = TimeSpan.Zero;
        var samples = new List<ModalPoint>();
        nint dialog = 0;
        var lastPost = TimeSpan.Zero;
        var closeRequested = false;
        var closeAfter = TimeSpan.FromSeconds(autoClose ? 3 : 30);
        Task<bool>? pendingRead = null;
        while (clock.Elapsed < closeAfter + TimeSpan.FromSeconds(12))
        {
            var windows = Win32DialogDetector.Snapshot();
            var candidate = DialogRule.FindHold(windows, pid);
            if (candidate is { ClassName: "#32770" } box && box.Pid == pid && box.RootOwner == frame &&
                (box.Hwnd == dialog || ContainsLabel(box.Hwnd, label)))
            {
                if (dialog == 0)
                {
                    dialog = box.Hwnd;
                    foundAt = clock.Elapsed;
                }
                var position = windows.FindIndex(window => window.Hwnd == dialog);
                var dialogBounds = Bounds(dialog);
                var witnessBounds = Bounds(witness);
                var visible = new List<Rectangle> { dialogBounds };
                foreach (var above in windows.Take(position).Where(window =>
                    window.Visible && !window.Iconic && (GetWindowLongPtr(window.Hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_LAYERED) == 0 &&
                    !IsCloaked(above: window.Hwnd)))
                    Subtract(visible, Bounds(above.Hwnd));
                samples.Add(new(DateTimeOffset.UtcNow, clock.ElapsedMilliseconds, GetForegroundWindow().ToInt64(), dialog.ToInt64(),
                    position, windows.FindIndex(window => window.Hwnd == witness),
                    windows.FindIndex(window => window.Hwnd == hold.ProbeShield), DrawingBounds.From(dialogBounds),
                    DrawingBounds.From(witnessBounds), visible.Select(DrawingBounds.From).ToArray()));
                if (clock.Elapsed - foundAt >= closeAfter && clock.Elapsed - lastPost >= TimeSpan.FromMilliseconds(500) &&
                    DialogRule.FindHold(Win32DialogDetector.Snapshot(), pid) == candidate && ContainsLabel(dialog, label))
                {
                    // Each retry revalidates the nonce, exact owner, process and class.
                    closeRequested |= PostMessage(dialog, Close, 0, 0);
                    lastPost = clock.Elapsed;
                }
            }
            else if (dialog != 0)
                break;
            Thread.Sleep(100);
        }
        return new(dialog != 0, closeRequested, [.. samples]);

        bool ContainsLabel(nint window, string expected)
        {
            // Do not launch concurrent provider calls if a previous UIA read timed out.
            if (pendingRead is { IsCompleted: false })
                return false;
            _ = pendingRead?.Exception;
            pendingRead = Task.Run(() =>
            {
                var element = AutomationElement.FromHandle(window);
                var text = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
                return element.FindAll(TreeScope.Descendants, text).Cast<AutomationElement>()
                    .Count(child => child.Current.Name == expected) == 1;
            });
            try { return pendingRead.WaitAsync(TimeSpan.FromMilliseconds(300)).GetAwaiter().GetResult(); }
            catch (Exception error) when (error is TimeoutException or ElementNotAvailableException or COMException or ArgumentException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    private static bool IsCloaked(nint above) => ReadDwmInt(above, DwmCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static Rectangle Bounds(nint window)
    {
        if (DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, out var rectangle, Marshal.SizeOf<RECT>()) != 0 &&
            !GetWindowRect(window, out rectangle))
            return Rectangle.Empty;
        return Rectangle.FromLTRB(rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom);
    }

    private static void Subtract(List<Rectangle> remaining, Rectangle occlusion)
    {
        for (var index = remaining.Count - 1; index >= 0; index--)
        {
            var original = remaining[index];
            var intersection = Rectangle.Intersect(original, occlusion);
            if (intersection.Width <= 0 || intersection.Height <= 0)
                continue;
            remaining.RemoveAt(index);
            Add(original.Left, original.Top, original.Right, intersection.Top);
            Add(original.Left, intersection.Bottom, original.Right, original.Bottom);
            Add(original.Left, intersection.Top, intersection.Left, intersection.Bottom);
            Add(intersection.Right, intersection.Top, original.Right, intersection.Bottom);
        }

        void Add(int left, int top, int right, int bottom)
        {
            if (right > left && bottom > top)
                remaining.Add(Rectangle.FromLTRB(left, top, right, bottom));
        }
    }

    private static WindowPlacement Placement(nint window)
    {
        var placement = new WindowPlacement(Marshal.SizeOf<WindowPlacement>(), 0, 0, new(), new(), new());
        return GetWindowPlacement(window, ref placement) ? placement : throw new IOException("Could not read the disposable frame placement.");
    }

    private sealed record Survey(bool Identified, bool CloseRequested, ModalPoint[] Samples);
    private sealed record ModalPoint(DateTimeOffset ObservedAt, long Milliseconds, long Foreground, long Modal, int ModalZ, int WitnessZ, int HoldZ,
        DrawingBounds ModalBounds, DrawingBounds WitnessBounds, DrawingBounds[] EstimatedUnobscuredModalBounds);
    private readonly record struct DrawingBounds(int Left, int Top, int Right, int Bottom)
    {
        internal static DrawingBounds From(Rectangle rectangle) => new(rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct WindowPlacement(int Length, int Flags, int ShowCommand, POINT Minimum, POINT Maximum, RECT Normal);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int ReadDwmInt(nint hwnd, int attribute, out int value, int bytes);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(nint window, in WindowPlacement placement);
}
#endif
