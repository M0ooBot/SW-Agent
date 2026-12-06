using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using SwAgent.Core.Safety;
using Xunit;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace SwAgent.Bridge.Tests.Tray;

/// <summary>
/// Native screenshots of the safety mode in the real tray (SPEC/11 §5.1 items 3, 5 and 6): the start-up notification in Ask
/// and in Auto, the notification-area badge, the menu with its Safety mode submenu, Auto's first-time window, the setup
/// window and the report of a change that cannot be saved. The windows are shown programmatically (no mouse input) over a
/// bridge of fake workers and captured from the screen at the desktop's own DPI. Opt-in: set SWAGENT_SAFETY_MODE_CAPTURE
/// to an output folder, and SWAGENT_SAFETY_MODE_NATIVE_DPI to the DPI the desktop must have; run this class alone on a
/// dedicated, unlocked desktop (a hosted runner), since it shows real windows and notifications.
/// </summary>
public sealed class SafetyModeDesktopTests
{
    private const string Instance = "s11b-capture";

    [Fact]
    public async Task Capture_the_safety_mode_in_the_real_tray()
    {
        var output = Environment.GetEnvironmentVariable("SWAGENT_SAFETY_MODE_CAPTURE");
        var expected = Environment.GetEnvironmentVariable("SWAGENT_SAFETY_MODE_NATIVE_DPI");
        Assert.SkipUnless(output is not null && expected is "96" or "144",
            "Set SWAGENT_SAFETY_MODE_CAPTURE and SWAGENT_SAFETY_MODE_NATIVE_DPI on a dedicated interactive Windows desktop.");
        Assert.True(Path.IsPathFullyQualified(output!));
        Directory.CreateDirectory(output!);
        var dpi = int.Parse(expected!, CultureInfo.InvariantCulture);

        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            Instance = Instance,
            // Ask, saved by the tray: settings.json and the bridge's own record agree.
            BeforeStart = root =>
            {
                File.WriteAllText(root.SettingsJsonPath, """{"safetyMode": "ask", "safetyModeSince": "2026-12-05T12:00:00.0000000+00:00"}""");
                File.WriteAllText(root.SafetyModeRecordPath, """{"mode": "ask", "since": "2026-12-05T12:00:00.0000000+00:00"}""");
            },
        });
        Assert.Equal(SafetyMode.Ask, bridge.Host.SafetyMode.Current);
        var desk = new DesktopCapture(output!, dpi);

        WriteApprovalRenderTests.RunSta(() =>
        {
            // Per-monitor v2 for every window this thread creates, as the product's manifest sets for its process.
            Assert.NotEqual(0, SetThreadDpiAwarenessContext(-4));
            var tray = new TrayIcon(bridge.Host, Instance, () => { }, bridge.Log);
            try
            {
                // The start-up notification in Ask, and the badge.
                desk.CaptureNotice("notice-ask");
                desk.Promote(tray);
                desk.CaptureIcon(tray, "badge-ask");

                // The menu with the Safety mode submenu open, Ask checked.
                desk.CaptureMenu(tray, "menu-ask");

                // Auto's first-time window: as it opens (the verb not yet armed) and armed.
                var window = new AutoModeWindow();
                window.Show();
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                Pump(TimeSpan.FromMilliseconds(400));
                desk.Capture("auto-window-arming", () => handle, chrome: true);
                Pump(WriteApprovalWindow.ArmDelay + TimeSpan.FromMilliseconds(300));
                desk.Capture("auto-window", () => handle, chrome: true);
                Assert.True(window.TryConfirm());

                // Auto, set as the window does: the badge, the menu and, after a restart of the tray, its notification.
                Assert.Null(bridge.Host.SetSafetyMode(SafetyMode.Auto, confirmAuto: true));
                Pump(TimeSpan.FromMilliseconds(500));
                desk.CaptureIcon(tray, "badge-auto");
                desk.CaptureMenu(tray, "menu-auto");
                tray.Dispose();
                Pump(TimeSpan.FromSeconds(6)); // the Ask notification times out of view
                tray = new TrayIcon(bridge.Host, Instance, () => { }, bridge.Log);
                desk.CaptureNotice("notice-auto");

                // The setup window's Safety mode group, Auto selected.
                tray.OpenAgentSetup(firstRun: true);
                Pump(TimeSpan.FromSeconds(2));
                desk.Capture("setup-window", () => FindWindow(null, "SW-Agent setup (" + Instance + ")"), chrome: true);
                PostMessage(FindWindow(null, "SW-Agent setup (" + Instance + ")"), 0x0010, 0, 0); // WM_CLOSE

                // A change over an unreadable settings.json: refused, reported, the mode unchanged.
                Pump(TimeSpan.FromSeconds(6));
                File.WriteAllText(bridge.DataRoot.SettingsJsonPath, "{ not json");
                Assert.False(tray.ChooseSafetyMode(SafetyMode.Guarded));
                Assert.Equal(SafetyMode.Auto, bridge.Host.SafetyMode.Current);
                desk.CaptureNotice("notice-not-saved");
            }
            finally
            {
                tray.Dispose();
            }
        }, TimeSpan.FromSeconds(120));

        desk.WriteManifest("capture", bridge.Log.Lines);

    }

    /// <summary>
    /// SPEC/11 §8 and §12 S5: Ask's override review in the real tray at the desktop's DPI: a write that also needs its confirmation
    /// (one window, the write review inside), while its verb arms and armed; an unrestricted snippet with the session checkbox ticked
    /// and its warning; an observed read; and the Safety mode submenu listing a session allowance with Revoke.
    /// </summary>
    [Fact]
    public async Task Capture_the_override_review_in_the_real_tray()
    {
        var output = Environment.GetEnvironmentVariable("SWAGENT_SAFETY_MODE_CAPTURE");
        var expected = Environment.GetEnvironmentVariable("SWAGENT_SAFETY_MODE_NATIVE_DPI");
        Assert.SkipUnless(output is not null && expected is "96" or "144",
            "Set SWAGENT_SAFETY_MODE_CAPTURE and SWAGENT_SAFETY_MODE_NATIVE_DPI on a dedicated interactive Windows desktop.");
        Assert.True(Path.IsPathFullyQualified(output!));
        Directory.CreateDirectory(output!);
        var dpi = int.Parse(expected!, CultureInfo.InvariantCulture);

        await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
        {
            Instance = Instance + "-s5",
            BeforeStart = root =>
            {
                File.WriteAllText(root.SettingsJsonPath, """{"safetyMode": "ask", "safetyModeSince": "2026-12-06T12:00:00.0000000+00:00"}""");
                File.WriteAllText(root.SafetyModeRecordPath, """{"mode": "ask", "since": "2026-12-06T12:00:00.0000000+00:00"}""");
            },
        });
        var desk = new DesktopCapture(output!, dpi);

        WriteApprovalRenderTests.RunSta(() =>
        {
            Assert.NotEqual(0, SetThreadDpiAwarenessContext(-4));
            var tray = new TrayIcon(bridge.Host, Instance + "-s5", () => { }, bridge.Log);
            try
            {
                Show(OverrideReviewRenderTests.WriteReview(), "override-write", arming: true);
                Show(OverrideReviewRenderTests.WriteReviewWithMany(), "override-batch", arming: true);
                Show(OverrideReviewRenderTests.UnrestrictedReview(), "override-unrestricted", forSession: true);
                Show(OverrideReviewRenderTests.ReadReview(), "override-observed-read");

                // A session allowance, as the review's checkbox grants it, listed in the Safety mode submenu with Revoke.
                Assert.NotNull(bridge.Host.Allowances.Grant("capture-session", "Claude Code", [SafetyRules.ScopeStepEquations, SafetyRules.ProofLiveTargetReferenced],
                    "c_01JD0000000000000000000000"));
                desk.Promote(tray);
                tray.FillAllowances();
                desk.CaptureMenu(tray, "menu-allowances");
            }
            finally
            {
                tray.Dispose();
            }

            void Show(OverrideReview review, string name, bool arming = false, bool forSession = false)
            {
                var window = new OverrideReviewWindow(review);
                window.Show();
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                Pump(TimeSpan.FromMilliseconds(400));
                // As it opens: what is in view before any scrolling, the verb not yet armed.
                if (arming)
                    desk.Capture(name + "-arming", () => handle, chrome: true);
                Pump(WriteApprovalWindow.ArmDelay + TimeSpan.FromMilliseconds(300));
                // Read to the end, the box ticked where asked, and armed.
                window.ScrollToEnd();
                if (forSession)
                    OverrideReviewRenderTests.TickForSession(window);
                Pump(WriteApprovalWindow.ArmDelay + TimeSpan.FromMilliseconds(300));
                desk.Capture(name, () => handle, chrome: true);
                window.Close();
                Pump(TimeSpan.FromMilliseconds(300));
            }
        }, TimeSpan.FromSeconds(120));

        desk.WriteManifest("capture-s5", bridge.Log.Lines);
    }

    // Captures windows from the screen at the desktop's DPI into one folder, and records each frame for the manifest.
    private sealed class DesktopCapture(string output, int dpi)
    {
        public JsonArray Frames { get; } = [];

        public JsonArray Notes { get; } = [];

        // The frames, the screens and the tray's log lines, as capture-<dpi>.json; every frame must be at the expected DPI.
        public void WriteManifest(string name, IEnumerable<string> log)
        {
            foreach (var line in log.Where(line => line.StartsWith("tray.", StringComparison.Ordinal)))
                Notes.Add(line);
            var manifest = new JsonObject
            {
                ["expectedDpi"] = dpi,
                ["session"] = Process.GetCurrentProcess().SessionId,
                ["screens"] = new JsonArray([.. Forms.Screen.AllScreens.Select(screen => (JsonNode?)screen.Bounds.ToString())]),
                ["frames"] = Frames.DeepClone(),
                ["notes"] = Notes.DeepClone(),
            };
            File.WriteAllText(Path.Combine(output, $"{name}-{dpi}.json"), manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Assert.All(Frames, frame => Assert.Equal(dpi, frame!["dpi"]!.GetValue<int>()));
        }

        // A new icon goes under the ^ on Windows 11 and Server 2025. On this dedicated desktop, turn it on for the taskbar the
        // way Settings does (Explorer's record of this executable's icon), so the badge is seen where the user sees it.
        public void Promote(TrayIcon tray)
        {
            if (TrayPresence.Identity(tray.NotifyIcon) is not { } identity || Environment.ProcessPath is not { } exe)
                return;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                using (var settings = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings"))
                {
                    foreach (var key in settings?.GetSubKeyNames() ?? [])
                    {
                        using var entry = settings!.OpenSubKey(key, writable: true);
                        if (entry?.GetValue("ExecutablePath") is string path && entry.GetValue("UID") is int uid && unchecked((uint)uid) == identity.Id &&
                            string.Equals(TrayPresence.ExpandKnownFolder(path), exe, StringComparison.OrdinalIgnoreCase))
                        {
                            entry.SetValue("IsPromoted", 1, Microsoft.Win32.RegistryValueKind.DWord);
                            Pump(TimeSpan.FromSeconds(2));
                            Notes.Add("the icon was turned on for the taskbar");
                            return;
                        }
                    }
                }
                Pump(TimeSpan.FromMilliseconds(500));
            }
            Notes.Add("Explorer wrote no record of the icon to turn on");
        }

        // The notification as a banner; when the desktop shows no banner (a server image may hold them back), as Windows'
        // notification centre lists it (Windows+N), captured on the whole screen.
        public void CaptureNotice(string name)
        {
            if (Capture(name, FindToast, chrome: false))
                return;
            keybd_event(0x5B, 0, 0, 0);
            keybd_event(0x4E, 0, 0, 0);
            keybd_event(0x4E, 0, 2, 0);
            keybd_event(0x5B, 0, 2, 0);
            Pump(TimeSpan.FromSeconds(2));
            Save(name + "-centre", FindWindow("Shell_TrayWnd", null), Forms.Screen.PrimaryScreen!.Bounds);
            keybd_event(0x1B, 0, 0, 0);
            keybd_event(0x1B, 0, 2, 0);
            Pump(TimeSpan.FromSeconds(1));
        }

        public void CaptureMenu(TrayIcon tray, string name)
        {
            var menu = tray.NotifyIcon.ContextMenuStrip!;
            var area = Forms.Screen.PrimaryScreen!.WorkingArea;
            menu.Show(new Drawing.Point(area.Right - 40, area.Bottom - 20));
            Pump(TimeSpan.FromMilliseconds(300));
            var submenu = menu.Items.OfType<Forms.ToolStripMenuItem>().Single(item => item.Text?.StartsWith("Safety mode", StringComparison.Ordinal) == true);
            submenu.Select();
            submenu.ShowDropDown();
            Pump(TimeSpan.FromMilliseconds(400));
            var bounds = Drawing.Rectangle.Union(Bounds(menu.Handle, chrome: false), Bounds(submenu.DropDown.Handle, chrome: false));
            Save(name, menu.Handle, bounds);
            menu.Close();
            Pump(TimeSpan.FromMilliseconds(200));
        }

        public void CaptureIcon(TrayIcon tray, string name)
        {
            if (TrayPresence.Identity(tray.NotifyIcon) is not { } identity ||
                Shell_NotifyIconGetRect(new NotifyIconIdentifier { Size = Marshal.SizeOf<NotifyIconIdentifier>(), Window = identity.Window, Id = identity.Id }, out var rect) != 0)
            {
                Notes.Add($"{name}: the notification area did not report the icon's place");
                return;
            }
            var icon = Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            if (icon.Width <= 0 || icon.Height <= 0)
            {
                Notes.Add($"{name}: the icon is in the hidden-icon overflow");
                return;
            }
            // The icon and a margin of the taskbar around it.
            icon.Inflate(icon.Width, icon.Height / 4);
            Save(name, FindWindow("Shell_TrayWnd", null), icon);
        }

        public bool Capture(string name, Func<nint> find, bool chrome)
        {
            nint handle = 0;
            var clock = Stopwatch.StartNew();
            while ((handle = find()) == 0 && clock.Elapsed < TimeSpan.FromSeconds(10))
                Pump(TimeSpan.FromMilliseconds(200));
            if (handle == 0)
            {
                Notes.Add($"{name}: no window appeared");
                return false;
            }
            if (!chrome)
            {
                Pump(TimeSpan.FromMilliseconds(1200)); // a notification slides in
                Save(name, handle, Bounds(handle, chrome));
                return true;
            }
            // The pointer is parked in a corner, away from the window, so no hover highlight or cursor is in the frame.
            var screen = Forms.Screen.PrimaryScreen!.Bounds;
            SetCursorPos(screen.Left, screen.Bottom - 1);
            // A window is captured in front of everything else, and the capture proves it: every probe point of the frame
            // belongs to the window's own top-level window.
            Assert.True(SetWindowPos(handle, -1, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040));
            try
            {
                Pump(TimeSpan.FromMilliseconds(500));
                var bounds = OwnPixels(handle, Bounds(handle, chrome));
                // At a fractional scale DWM's frame bounds start one pixel left of the drawn frame, which shows the backdrop as a
                // dashed column; the window's own hit-test area covers it, so OwnPixels keeps it. Drop that column there.
                if (GetDpiForWindow(handle) % 96 != 0)
                    bounds = Drawing.Rectangle.FromLTRB(bounds.Left + 1, bounds.Top, bounds.Right, bounds.Bottom);
                var covered = Probes(bounds).Where(point => GetAncestor(WindowFromPoint(point), 2) != handle).ToArray();
                Assert.True(covered.Length == 0, $"{name}: another window covers the frame at {string.Join(", ", covered.Select(p => $"({p.X},{p.Y})"))}");
                Save(name, handle, bounds);
                Frames[^1]!["topLevelWindow"] = $"0x{handle:X}";
                Frames[^1]!["inFront"] = true;
                return true;
            }
            finally
            {
                SetWindowPos(handle, -2, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            }
        }

        public void Save(string name, nint window, Drawing.Rectangle bounds)
        {
            using var bitmap = new Drawing.Bitmap(bounds.Width, bounds.Height, Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var graphics = Drawing.Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(bounds.Location, Drawing.Point.Empty, bounds.Size);
            var file = $"{name}-{dpi}.png";
            bitmap.Save(Path.Combine(output, file), Drawing.Imaging.ImageFormat.Png);
            Frames.Add(new JsonObject
            {
                ["state"] = name,
                ["file"] = file,
                ["dpi"] = (int)GetDpiForWindow(window),
                ["screenBounds"] = new JsonArray(bounds.X, bounds.Y, bounds.Width, bounds.Height),
            });
        }
    }

    // Windows' toast: a CoreWindow titled "New notification" in the shell's process.
    private static nint FindToast()
    {
        nint found = 0;
        EnumWindows((window, _) =>
        {
            var name = new char[256];
            var length = GetClassName(window, name, name.Length);
            if (new string(name, 0, length) == "Windows.UI.Core.CoreWindow" && IsWindowVisible(window))
            {
                var title = new char[256];
                var titleLength = GetWindowText(window, title, title.Length);
                if (new string(title, 0, titleLength) == "New notification")
                {
                    found = window;
                    return false;
                }
            }
            return true;
        }, 0);
        return found;
    }

    // The frame's own pixels: DWM's frame bounds can include a rounding pixel of whatever lies behind at a fractional scale, so each
    // edge moves in (at most two pixels) until its middle belongs to the window.
    private static Drawing.Rectangle OwnPixels(nint handle, Drawing.Rectangle bounds)
    {
        bool Own(int x, int y) => GetAncestor(WindowFromPoint(new NativePoint(x, y)), 2) == handle;
        int left = bounds.Left, top = bounds.Top, right = bounds.Right - 1, bottom = bounds.Bottom - 1;
        int midX = (left + right) / 2, midY = (top + bottom) / 2;
        for (var i = 0; i < 2 && !Own(left, midY); i++) left++;
        for (var i = 0; i < 2 && !Own(right, midY); i++) right--;
        for (var i = 0; i < 2 && !Own(midX, top); i++) top++;
        for (var i = 0; i < 2 && !Own(midX, bottom); i++) bottom--;
        return Drawing.Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }

    // The centre and a point inside each corner of a frame, in physical screen pixels.
    private static NativePoint[] Probes(Drawing.Rectangle bounds) =>
    [
        new(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2),
        new(bounds.Left + 12, bounds.Top + 12), new(bounds.Right - 12, bounds.Top + 12),
        new(bounds.Left + 12, bounds.Bottom - 12), new(bounds.Right - 12, bounds.Bottom - 12),
    ];

    private static Drawing.Rectangle Bounds(nint window, bool chrome)
    {
        Rect rect;
        if (!chrome || DwmGetWindowAttribute(window, 9, out rect, Marshal.SizeOf<Rect>()) != 0)
            Assert.True(GetWindowRect(window, out rect));
        return Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(time, DispatcherPriority.Background, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public int Size;
        public nint Window;
        public uint Id;
        public Guid Item;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, [Out] char[] name, int length);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, [Out] char[] text, int length);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern nint SetThreadDpiAwarenessContext(nint context);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nint extra);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out Rect value, int size);

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(in NotifyIconIdentifier identifier, out Rect location);
}
