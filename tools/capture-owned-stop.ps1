[CmdletBinding()]
param(
    [Parameter(Mandatory)][int] $TargetPid,
    [Parameter(Mandatory)][long] $IconWindow,
    [Parameter(Mandatory)][uint32] $IconId,
    [Parameter(Mandatory)][ValidateSet(96, 144)][int] $Dpi,
    [Parameter(Mandatory)][string] $OutputFolder
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing,WindowsBase,UIAutomationClient,UIAutomationTypes
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class StopCapture
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IconIdentifier
    {
        public int Size;
        public IntPtr Window;
        public uint Id;
        public Guid Guid;
    }

    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr FindWindow(string name, string title);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr order, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Rect rect, int size);
    [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref IconIdentifier icon, out Rect rect);

    public static uint Owner(IntPtr hwnd)
    {
        uint process;
        GetWindowThreadProcessId(hwnd, out process);
        return process;
    }

    public static Rect IconRect(IntPtr window, uint id)
    {
        var icon = new IconIdentifier { Size = Marshal.SizeOf(typeof(IconIdentifier)), Window = window, Id = id };
        Rect rect;
        Marshal.ThrowExceptionForHR(Shell_NotifyIconGetRect(ref icon, out rect));
        return rect;
    }

    public static Rect Bounds(IntPtr hwnd, bool chrome)
    {
        Rect rect;
        if (chrome)
            Marshal.ThrowExceptionForHR(DwmGetWindowAttribute(hwnd, 9, out rect, Marshal.SizeOf(typeof(Rect))));
        else if (!GetWindowRect(hwnd, out rect))
            throw new InvalidOperationException("Cannot read the popup bounds.");
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            throw new InvalidOperationException("Empty window bounds.");
        return rect;
    }
}
"@

function Wait-For([string] $What, [scriptblock] $Probe) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $value = & $Probe
        if ($value) { return $value }
        Start-Sleep -Milliseconds 100
    } while ($clock.Elapsed.TotalSeconds -lt 6)
    throw "Timed out waiting for $What."
}

function Find-Control($Root, [string] $Caption) {
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Caption)
    $Root.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
}

function Find-Window([string] $Title) {
    $root = [Windows.Automation.AutomationElement]::RootElement
    $condition = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $TargetPid),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Title),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,
            [Windows.Automation.ControlType]::Window))
    $root.FindFirst([Windows.Automation.TreeScope]::Children, $condition)
}

function Find-FixtureIcon {
    $desktop = [Windows.Automation.AutomationElement]::RootElement
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$shellPid)
    foreach ($window in $desktop.FindAll([Windows.Automation.TreeScope]::Children, $condition)) {
        if ($window.Current.ClassName -notin 'Shell_TrayWnd', 'NotifyIconOverflowWindow', 'TopLevelWindowForOverflowXamlIsland') {
            continue
        }
        foreach ($element in $window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition)) {
            if (!$element.Current.IsOffscreen -and $element.Current.Name -like 'SW-Agent (f7-fixture)*') {
                return $element
            }
        }
    }
}

function Find-IconAtPoint($Point) {
    $element = [Windows.Automation.AutomationElement]::FromPoint($Point)
    $walker = [Windows.Automation.TreeWalker]::RawViewWalker
    while ($element -and $element.Current.ProcessId -eq $shellPid) {
        if ($element.Current.Name -like 'SW-Agent (f7-fixture)*') { return $element }
        $element = $walker.GetParent($element)
    }
}

function Invoke-Approved($Control) {
    if (!$Control.Current.IsEnabled -or $Control.Current.IsOffscreen -or $Control.Current.ProcessId -ne $TargetPid) {
        throw "The fixture control is not eligible: $($Control.Current.Name)"
    }
    $pattern = $Control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
}

function Save-Frame([IntPtr] $Window, [string] $State, [bool] $Chrome) {
    if ([StopCapture]::Owner($Window) -ne $TargetPid) { throw "Capture window is not owned by the fixture." }
    $actualDpi = [StopCapture]::GetDpiForWindow($Window)
    if ($actualDpi -ne $Dpi) { throw "Window $State is $actualDpi DPI, expected $Dpi." }
    $bounds = [StopCapture]::Bounds($Window, $Chrome)
    $width = $bounds.Right - $bounds.Left
    $height = $bounds.Bottom - $bounds.Top
    $bitmap = [Drawing.Bitmap]::new($width, $height, [Drawing.Imaging.PixelFormat]::Format24bppRgb)
    try {
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.CopyFromScreen($bounds.Left, $bounds.Top, 0, 0, $bitmap.Size)
        } finally { $graphics.Dispose() }
        $bitmap.SetResolution($actualDpi, $actualDpi)
        $filename = "owned-act-$State-$Dpi.png"
        $bitmap.Save((Join-Path $OutputFolder $filename), [Drawing.Imaging.ImageFormat]::Png)
        $script:frames += [ordered]@{
            state = $State; hwnd = $Window.ToInt64(); dpi = $actualDpi; chrome = $Chrome
            screenBounds = @($bounds.Left, $bounds.Top, $width, $height)
            file = $filename
        }
    } finally { $bitmap.Dispose() }
}

$desktopContext = [StopCapture]::SetThreadDpiAwarenessContext([IntPtr](-4))
if ($desktopContext -eq [IntPtr]::Zero) { throw 'Cannot enter per-monitor-v2 DPI awareness.' }
try {
    if ([StopCapture]::Owner([IntPtr]$IconWindow) -ne $TargetPid) { throw 'Fixture icon ownership changed.' }
    $taskbar = [StopCapture]::FindWindow('Shell_TrayWnd', $null)
    if ($taskbar -eq [IntPtr]::Zero) { throw 'This session has no Explorer taskbar.' }
    $shellPid = [StopCapture]::Owner($taskbar)
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    if ((Get-Process -Id $TargetPid).SessionId -ne $session -or (Get-Process -Id $shellPid).SessionId -ne $session) {
        throw 'Explorer, driver and fixture must share the interactive session.'
    }

    $notice = Wait-For 'the input-hold window' { Find-Window 'SW-Agent (f7-fixture)' }
    $stop = Wait-For 'the enabled Stop now control' { Find-Control $notice 'Stop now' }
    if (![IO.Directory]::Exists($OutputFolder)) { [void][IO.Directory]::CreateDirectory($OutputFolder) }
    $script:frames = @()
    $noticeHandle = [IntPtr]$notice.Current.NativeWindowHandle
    Save-Frame $noticeHandle 'hold' $true

    # Verify Shell accepted this exact icon registration, then locate its tooltip in Explorer's
    # taskbar or overflow panel. On some Windows builds the icon rectangle identifies the chevron.
    [void][StopCapture]::IconRect([IntPtr]$IconWindow, $IconId)
    $icon = Find-FixtureIcon
    if (!$icon) {
        $taskbarElement = [Windows.Automation.AutomationElement]::FromHandle($taskbar)
        $overflow = Find-Control $taskbarElement 'Show Hidden Icons'
        if (!$overflow) { $overflow = Find-Control $taskbarElement 'Notification Chevron' }
        if (!$overflow -or $overflow.Current.ProcessId -ne $shellPid) {
            throw 'The fixture icon is not visible and Explorer did not expose its overflow control.'
        }
        $overflow.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $icon = Wait-For 'the fixture icon in Explorer overflow' { Find-FixtureIcon }
    }
    $bounds = $icon.Current.BoundingRectangle
    if ($bounds.IsEmpty -or $bounds.Width -le 0 -or $bounds.Height -le 0) { throw 'The fixture icon has no visible bounds.' }
    $point = [Windows.Point]::new([Math]::Floor($bounds.Left + $bounds.Width / 2),
        [Math]::Floor($bounds.Top + $bounds.Height / 2))

    # Move our topmost tool window out of Explorer's way only if it covers the fixture icon.
    if (!(Find-IconAtPoint $point)) {
        $nativePoint = New-Object StopCapture+Point
        $nativePoint.X = [int]$point.X
        $nativePoint.Y = [int]$point.Y
        if ([StopCapture]::Owner([StopCapture]::WindowFromPoint($nativePoint)) -eq $TargetPid) {
            $noticeBounds = [StopCapture]::Bounds($noticeHandle, $true)
            if (![StopCapture]::SetWindowPos($noticeHandle, [IntPtr]::Zero, $noticeBounds.Left, $noticeBounds.Top - 260, 0, 0, 0x15)) {
                throw 'Cannot move the fixture tool window out of Explorer overflow.'
            }
        }
    }

    $cursor = New-Object StopCapture+Point
    if (![StopCapture]::GetCursorPos([ref]$cursor)) { throw 'Cannot read the cursor on this input desktop.' }
    try {
        [void](Wait-For 'a stable clickable fixture icon' {
            $current = Find-FixtureIcon
            if (!$current) { return }
            $rect = $current.Current.BoundingRectangle
            if ($rect.IsEmpty -or $rect.Width -le 0 -or $rect.Height -le 0) { return }
            $click = [Windows.Point]::new([Math]::Floor($rect.Left + $rect.Width / 2),
                [Math]::Floor($rect.Top + $rect.Height / 2))
            if (![StopCapture]::SetCursorPos([int]$click.X, [int]$click.Y)) {
                throw 'Cannot move the cursor on this input desktop.'
            }
            if (Find-IconAtPoint $click) { return $true }

            # XAML Explorer sometimes hit-tests only the overflow host. Revalidate the exact
            # descendant and that the point still belongs to its rectangle within that host.
            $hit = [Windows.Automation.AutomationElement]::FromPoint($click)
            $freshIcon = Find-FixtureIcon
            if ($hit.Current.ProcessId -eq $shellPid -and $hit.Current.ClassName -eq 'TopLevelWindowForOverflowXamlIsland' -and
                $freshIcon -and $freshIcon.Current.BoundingRectangle.Contains($click)) { return $true }
        })
        [StopCapture]::mouse_event(0x0018, 0, 0, 0, [UIntPtr]::Zero)
        $menu = Wait-For 'the actual fixture tray menu' {
            $handle = [StopCapture]::GetForegroundWindow()
            if ([StopCapture]::Owner($handle) -eq $TargetPid) {
                $element = [Windows.Automation.AutomationElement]::FromHandle($handle)
                if ((Find-Control $element 'Quit') -and (Find-Control $element 'Force stop')) { $handle }
                else {
                    # NotifyIcon can keep its owner HWND foreground while the drop-down is visible.
                    $root = [Windows.Automation.AutomationElement]::RootElement
                    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $TargetPid)
                    foreach ($candidate in $root.FindAll([Windows.Automation.TreeScope]::Children, $condition)) {
                        if (!$candidate.Current.IsOffscreen -and (Find-Control $candidate 'Quit') -and (Find-Control $candidate 'Force stop')) {
                            [IntPtr]$candidate.Current.NativeWindowHandle
                            break
                        }
                    }
                }
            }
        }
        Save-Frame $menu 'menu' $false
    } finally { [void][StopCapture]::SetCursorPos($cursor.X, $cursor.Y) }

    # Move focus to the fixture's own notification. This dismisses the transient tray popup.
    # Use the fixture control's automation pattern for the state transition.
    $stop.SetFocus()
    Start-Sleep -Milliseconds 200
    Invoke-Approved $stop
    $force = Wait-For 'the notification Force stop control' { Find-Control $notice 'Force stop' }
    Save-Frame ([IntPtr]$notice.Current.NativeWindowHandle) 'stopping' $true
    Invoke-Approved $force
    $confirmation = Wait-For 'the force-stop confirmation' {
        $handle = [StopCapture]::GetForegroundWindow()
        if ([StopCapture]::Owner($handle) -eq $TargetPid -and $handle -ne [IntPtr]$notice.Current.NativeWindowHandle) {
            $element = [Windows.Automation.AutomationElement]::FromHandle($handle)
            if ((Find-Control $element 'Cancel') -and (Find-Control $element 'Force stop')) { $element }
        }
    }
    Save-Frame ([IntPtr]$confirmation.Current.NativeWindowHandle) 'force-confirmation' $true
    Invoke-Approved (Find-Control $confirmation 'Force stop')
    [ordered]@{
        expectedDpi = $Dpi; session = $session; pid = $TargetPid; shellPid = $shellPid
        actions = @('Explorer notification icon right-click', 'Stop now', 'Force stop', 'Force stop confirmation')
        frames = $script:frames
    } | ConvertTo-Json -Depth 5 | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $OutputFolder "owned-act-$Dpi.json")
} finally {
    [void][StopCapture]::SetThreadDpiAwarenessContext($desktopContext)
}
