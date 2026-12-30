#!/usr/bin/env python3
r"""SPEC/11 S2 acceptance (unrestricted snippet and Auto approval skip) through a test-instance installed MCP path.

Starts a disposable SolidWorks of the given year, copies disposable fixtures under C:\SwAgentSpikes\s11s2, starts the
installed test-instance bridge pinned to that process (--sw-pid, --test-allow) and drives it through the installed shim.
Writes every answer to evidence.jsonl in the run folder. Never touches the production install or another SolidWorks.

  python3 tools/s11-s2-acceptance.py 2026 --fixtures 'C:\SwAgentSpikes\spec11\fixtures\<run>\s0b'
"""

import argparse
import hashlib
import importlib.util
from collections.abc import Mapping
from contextlib import contextmanager
import json
from pathlib import Path
import os
from queue import Empty, Queue
import re
from secrets import token_hex
import signal
from subprocess import PIPE, Popen, run
from threading import Thread, current_thread, main_thread
from time import monotonic, sleep, strftime, time

# Loaded by path: other scripts load this module from their own folders.
_options = importlib.util.spec_from_file_location("sw_user_options", Path(__file__).with_name("sw_user_options.py"))
sw_user_options = importlib.util.module_from_spec(_options)
_options.loader.exec_module(sw_user_options)
_crash = importlib.util.spec_from_file_location("sw_crash", Path(__file__).with_name("sw_crash.py"))
sw_crash = importlib.util.module_from_spec(_crash)
_crash.loader.exec_module(sw_crash)

POWERSHELL = ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command"]
class Installed(Mapping):
    """The SLDWORKS.exe of each year, from the folder that year registered: folders are named in installation order, so a
    name does not say the year and differs from one PC to another. Read when first asked for; every start checks the file
    version too."""

    YEARS = ("2024", "2026")

    def __init__(self):
        self.found = {}

    def __getitem__(self, year):
        if year not in self.YEARS:
            raise KeyError(year)
        if year not in self.found:
            key = rf"HKLM:\SOFTWARE\SolidWorks\SOLIDWORKS {year}\Setup"
            folder = ps(f"(Get-ItemProperty -LiteralPath '{key}' -ErrorAction SilentlyContinue).'SolidWorks Folder'; exit 0")
            if not folder:
                raise Failed(f"SolidWorks {year} has no SolidWorks Folder in {key}.")
            self.found[year] = folder.rstrip("\\") + "\\SLDWORKS.exe"
        return self.found[year]

    def __iter__(self):
        return iter(self.YEARS)

    def __len__(self):
        return len(self.YEARS)


SOLIDWORKS = Installed()
CASES = ["auto_unrestricted_basic", "auto_unrestricted_component_veto", "auto_unrestricted_saveas_veto", "auto_unrestricted_floor",
         "auto_unrestricted_assembly_copy", "auto_approval_skip", "auto_unrestricted_kit", "auto_unrestricted_interrupted",
         "guarded_unrestricted"]
# SC_MONITORPOWER -1 turns a display that already timed out back on: SolidWorks does not finish starting while it is off.
MONITOR_ON = ("Add-Type -Namespace W7 -Name S -MemberDefinition '[DllImport(\"user32.dll\")] public static extern System.IntPtr SendMessageTimeout("
              "System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l, uint f, uint t, out System.IntPtr r);'; $r = [IntPtr]::Zero; "
              "[void][W7.S]::SendMessageTimeout([IntPtr]0xffff, 0x0112, [IntPtr]0xF170, [IntPtr](-1), 2, 2000, [ref]$r)")
KEEP_AWAKE = """Add-Type -Namespace W -Name P -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);'
while ($true) { [void][W.P]::SetThreadExecutionState(0x80000003); Start-Sleep -Seconds 30 }
"""

# What the scripts below ask Windows about a SolidWorks: the object it registers, and whether it shows a dialog that asks
# something (a visible #32770 window of its process with a button, owned or not). SolidWorks' panels about an assembly being
# updated are progress, not questions: one reading "Components Updating", or "Components" or "Components Update" with a Close button.
WINDOWS = r"""
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Runtime.InteropServices; using System.Runtime.InteropServices.ComTypes;
public static class OwnSolidWorks {
  delegate bool Each(IntPtr window, IntPtr state);
  [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr window);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
  [DllImport("user32.dll")] static extern bool EnumWindows(Each each, IntPtr state);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, Each each, IntPtr state);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int size);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
  [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);
  [DllImport("ole32.dll")] static extern int CreateBindCtx(int reserved, out IBindCtx context);
  static string Class(IntPtr window) { var name = new StringBuilder(256); GetClassName(window, name, 256); return name.ToString(); }
  public static bool Asking(int id) {
    bool asking = false;
    EnumWindows(delegate (IntPtr window, IntPtr state) {
      uint owner; GetWindowThreadProcessId(window, out owner);
      if (owner != id || !IsWindowVisible(window) || Class(window) != "#32770") return true;
      bool button = false, close = false, updating = false, components = false;
      EnumChildWindows(window, delegate (IntPtr child, IntPtr other) {
        if (!IsWindowVisible(child)) return true;
        var text = new StringBuilder(2048); GetWindowText(child, text, 2048);
        if (Class(child) == "Button") { button = true; if (text.ToString().Replace("&", "") == "Close") close = true; }
        if (text.ToString().Contains("Components Updating")) updating = true;
        foreach (var line in text.ToString().Split('\n'))
          if (line.Trim() == "Components" || line.Trim() == "Components Update") components = true;
        return true;
      }, IntPtr.Zero);
      if (button && !updating && !(components && close)) asking = true;
      return true;
    }, IntPtr.Zero);
    return asking;
  }
  // Every visible dialog of the process, for the evidence of a run: its caption, whether it is owned, its buttons and texts.
  [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint command);
  public static string[] Dialogs(int id) {
    var found = new System.Collections.Generic.List<string>();
    EnumWindows(delegate (IntPtr window, IntPtr state) {
      uint owner; GetWindowThreadProcessId(window, out owner);
      if (owner != id || !IsWindowVisible(window) || Class(window) != "#32770") return true;
      var caption = new StringBuilder(512); GetWindowText(window, caption, 512);
      var buttons = new StringBuilder(); var texts = new StringBuilder();
      EnumChildWindows(window, delegate (IntPtr child, IntPtr other) {
        if (!IsWindowVisible(child)) return true;
        var text = new StringBuilder(2048); GetWindowText(child, text, 2048);
        if (Class(child) == "Button") buttons.Append("[" + text + "]"); else if (text.Length > 0) texts.Append(text + " ");
        return true;
      }, IntPtr.Zero);
      found.Add("caption=" + caption + " owned=" + (GetWindow(window, 4) != IntPtr.Zero) + " buttons=" + buttons + " text=" + texts);
      return true;
    }, IntPtr.Zero);
    return found.ToArray();
  }
  public static string ClassOf(IntPtr window) { return window == IntPtr.Zero ? "" : Class(window); }
  public static object Find(string name) {
    IRunningObjectTable table; GetRunningObjectTable(0, out table);
    IBindCtx context; CreateBindCtx(0, out context);
    IEnumMoniker monikers; table.EnumRunning(out monikers);
    var one = new IMoniker[1];
    while (monikers.Next(1, one, IntPtr.Zero) == 0) {
      string found; one[0].GetDisplayName(context, null, out found);
      if (found == name) { object instance; table.GetObject(one[0], out instance); return instance; }
    }
    return null;
  }
}
'@
# Every call on SolidWorks goes through here. PowerShell's own COM adapter cannot read SolidWorks' type information: a property
# then reads as nothing, without any error, and a loaded SolidWorks looks like one still starting. IDispatch needs none.
function Ask($target, [string]$name, [object[]]$arguments = @()) {
  if ($target -is [__ComObject]) {
    return [__ComObject].InvokeMember($name, [Reflection.BindingFlags]'InvokeMethod, GetProperty', $null, $target, $arguments)
  }
  # A stand-in of the tests.
  $member = $target.PSObject.Members[$name]
  if ($null -eq $member) { throw "No member $name" }
  if ($member -is [Management.Automation.PSMethodInfo]) { return $member.Invoke($arguments) }
  return $member.Value
}
"""

# Ends a disposable SolidWorks as docs/DESIGN.md says ("Ending a disposable SolidWorks"): killed while it is idle, never with
# ExitApp or a window close, which save the toolbar layout into the user's profile. Idle means: it has finished loading, its
# main window is there and takes input, it asks nothing, it uses little processor time over the whole settling time (at most a
# fifth of it: one still loading in a loop takes a whole core), and all of that has held without a break for the settling time. Its
# documents must all be the run's own (a saved or virtual one under one of the run's folders or in a "^" file; an untitled
# one only if the run saw itself make it, so that what a person typed into it is never discarded); they are closed without
# saving. All of it is looked at again right before the kill, and nothing is killed after the deadline, so that this script
# cannot kill later than whoever waits for it. One that is not idle is left running. Answers: gone, ended, or left: <why>.
CLOSE_SOLIDWORKS = WINDOWS + r"""
$process = Get-Process -Id __PID__ -ErrorAction SilentlyContinue
if (-not $process) { 'gone'; exit 0 }
# The handle first: from here on the process id cannot pass to another process under this script.
$null = $process.Handle
if ($process.StartTime.ToUniversalTime().Ticks -ne __TICKS__) { 'gone'; exit 0 }
$roots = @(__ROOTS__)
$titles = @(__TITLES__)
$deadline = (Get-Date).AddSeconds(__WAIT__)
function Idle {
  $sw = __LOOKUP__
  if ($null -eq $sw -or -not (Ask $sw 'StartupProcessCompleted')) { $script:why = 'still starting'; return $null }
  $process.Refresh()
  if (-not (__IDLE_WINDOW__) -or [OwnSolidWorks]::Asking($process.Id)) { $script:why = 'a dialog is open or its main window is not there'; return $null }
  return $sw
}
# A SolidWorks that is loading, busy or asking something is waited out; calls it rejects meanwhile are not failures.
$why = 'still starting'
$since = $null
$before = 0
while ($true) {
  if ($process.HasExited) { 'gone'; exit 0 }
  try {
    $sw = Idle
    $process.Refresh()
    $total = $process.TotalProcessorTime.TotalSeconds
    if ($null -eq $sw) { $since = $null }
    elseif (-not $since) { $why = 'it has not been idle for long enough'; $since = Get-Date; $before = $total }
    elseif ($total - $before -gt __BUDGET__) { $why = 'it is using the processor'; $since = Get-Date; $before = $total }
    elseif ($why -ne 'it is using the processor') { $why = 'it has not been idle for long enough' }
    if ($since -and ((Get-Date) - $since).TotalSeconds -ge __SETTLE__) {
      'idle: {0:0.00} s of processor time over {1:0} s' -f ($total - $before), ((Get-Date) - $since).TotalSeconds
      $why = 'its documents could not be read'
      $foreign = @(Ask $sw 'GetDocuments' | Where-Object { $null -ne $_ } | Where-Object {
        $path = [string](Ask $_ 'GetPathName')
        if (-not $path) { $titles -notcontains [string](Ask $_ 'GetTitle') }
        else { $path -notmatch '\^' -and -not ($roots | Where-Object { $path.StartsWith($_ + '\', [StringComparison]::OrdinalIgnoreCase) }) } })
      if ($foreign.Count -gt 0) { "left: it holds $($foreign.Count) document(s) the run did not make"; exit 0 }
      $why = 'its documents did not close'
      $null = Ask $sw 'CloseAllDocuments' @($true)
      $sw = Idle
      if ($null -ne $sw) {
        if (@(Ask $sw 'GetDocuments' | Where-Object { $null -ne $_ }).Count -gt 0) { $why = 'its documents did not close' }
        elseif ((Get-Date) -le $deadline) { $process.Kill(); break }
      }
      $since = $null
    }
  } catch { $since = $null }
  if ((Get-Date) -gt $deadline) { "left: $why"; exit 0 }
  Start-Sleep -Seconds __PAUSE__
}
if (-not $process.WaitForExit(30000)) { 'left: it did not end'; exit 0 }
'ended'
"""
LOOKUP = "[OwnSolidWorks]::Find('SolidWorks_PID___PID__')"
IDLE_WINDOW = "$process.MainWindowHandle -ne 0 -and [OwnSolidWorks]::IsWindowEnabled($process.MainWindowHandle)"
SETTLE_SECONDS = 60
# The processor time it may take over the settling time, as a share of one core: 12 s over 60 s.
IDLE_CPU = 0.2
# How long a start is waited for, and how long the end of one that never attached: a loaded PC and a slow add-in are waited out.
LOAD_SECONDS = 1800
# The titles of the documents that have no file yet.
UNTITLED = WINDOWS + r"""
$sw = __LOOKUP__
ConvertTo-Json -Compress -InputObject @(Ask $sw 'GetDocuments' | Where-Object { $null -ne $_ -and -not (Ask $_ 'GetPathName') } |
  ForEach-Object { [string](Ask $_ 'GetTitle') })
"""

# One file per disposable SolidWorks, named <pid>-<start ticks>: it tells one a run left behind from the user's own.
STARTED = r"C:\SwAgentSpikes\started-solidworks"
# Looks and starts in one call, so that a start is never left unrecorded. Nothing is started while any SolidWorks runs: one
# of an earlier run is still loading or was left, and any other is the user's, which no run touches or starts beside.
# Created through WMI with the install folder as working directory, as the S1c tooling does: a process started from a
# WSL-launched PowerShell stays in the interop job and its SolidWorks never finishes starting.
START_SOLIDWORKS = r"""
$ErrorActionPreference = 'Stop'
$running = @(Get-Process -Name '__NAME__' -ErrorAction SilentlyContinue | ForEach-Object {
  @{ pid = $_.Id; ours = [bool](Test-Path -LiteralPath "__FOLDER__\$($_.Id)-$($_.StartTime.ToUniversalTime().Ticks)") } })
if ($running.Count -gt 0) { ConvertTo-Json -Compress -InputObject @{ running = $running }; exit 0 }
$major = (Get-Item -LiteralPath '__EXE__').VersionInfo.FileMajorPart
if ($major -ne __MAJOR__) { ConvertTo-Json -Compress @{ major = $major }; exit 0 }
$temp = '__TEMP__'
New-Item -ItemType Directory -Force $temp | Out-Null
$count = @([IO.Directory]::EnumerateFiles($temp, 'swt*') | Where-Object { [IO.Path]::GetFileName($_) -match '__PATTERN__' }).Count
if ($count -gt __LIMIT__) { ConvertTo-Json -Compress @{ temporary = $count; folder = $temp }; exit 0 }
if (@([IO.Directory]::EnumerateFileSystemEntries($temp)).Count -gt 0) { ConvertTo-Json -Compress @{ used = $temp }; exit 0 }
# The user's environment as a normal start gets it, with only the temporary folder replaced. Nothing of it is changed: it is
# handed to the one process.
Add-Type -TypeDefinition @'
using System; using System.Collections.Generic; using System.Runtime.InteropServices; using System.Security.Principal;
public static class UserEnvironment {
  [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr block, IntPtr token, bool inherit);
  [DllImport("userenv.dll")] static extern bool DestroyEnvironmentBlock(IntPtr block);
  public static string[] Read() {
    IntPtr block;
    using (var user = WindowsIdentity.GetCurrent())
      if (!CreateEnvironmentBlock(out block, user.Token, false)) throw new System.ComponentModel.Win32Exception();
    try {
      var entries = new List<string>();
      for (var at = block; ; ) {
        var entry = Marshal.PtrToStringUni(at);
        if (string.IsNullOrEmpty(entry)) return entries.ToArray();
        entries.Add(entry);
        at = IntPtr.Add(at, (entry.Length + 1) * 2);
      }
    } finally { DestroyEnvironmentBlock(block); }
  }
}
'@
$environment = @([UserEnvironment]::Read() | Where-Object { -not $_.StartsWith('=') -and $_ -notmatch '^(TEMP|TMP)=' }) + "TEMP=$temp" + "TMP=$temp"
$startup = New-CimInstance -CimClass (Get-CimClass -ClassName Win32_ProcessStartup) -ClientOnly -Property @{ EnvironmentVariables = [string[]]$environment }
New-Item -ItemType Directory -Force '__FOLDER__' | Out-Null
$r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = '__COMMAND__'; CurrentDirectory = '__WORKING__'
  ProcessStartupInformation = $startup }
if ($r.ReturnValue -ne 0) { throw "Win32_Process.Create returned $($r.ReturnValue)" }
$p = Get-Process -Id $r.ProcessId
$ticks = $p.StartTime.ToUniversalTime().Ticks
# The record says where its temporary folder is, for whoever closes it later.
Set-Content -LiteralPath "__FOLDER__\$($r.ProcessId)-$ticks" -Value $temp -Encoding UTF8
ConvertTo-Json -Compress @{ pid = $r.ProcessId; ticks = $ticks }
"""


# SOLIDWORKS CAM writes each toolbar icon to a new swt*.tmp in the temporary folder and never deletes it. There are 65,535
# such names; with all of them taken, SolidWorks never finishes starting. So a disposable SolidWorks does not use the user's
# temporary folder: each gets a new empty one of the run's own, which goes once that SolidWorks has ended. The user's folder
# is never written to or cleaned by a run.
TEMP_ROOT = r"C:\SwAgentBuild\temp"
# The names that are CAM's: "swt" and up to four hexadecimal digits (PowerShell's -match ignores case).
TEMP_NAME = r"^swt[0-9A-F]{1,4}\.tmp$"
TEMP_LIMIT = 50000
COUNT_ICONS = r"""
@([IO.Directory]::EnumerateFiles('__FOLDER__', 'swt*') | Where-Object { [IO.Path]::GetFileName($_) -match '__PATTERN__' }).Count
"""


# A link to a folder is removed as itself, never walked into (Windows PowerShell's own recursive removal walks into one).
REMOVE_TEMP = r"""
$ErrorActionPreference = 'Stop'
function Remove-Own([string]$folder) {
  foreach ($inner in [IO.Directory]::GetDirectories($folder)) {
    if ([IO.File]::GetAttributes($inner) -band [IO.FileAttributes]::ReparsePoint) { [IO.Directory]::Delete($inner) } else { Remove-Own $inner }
  }
  foreach ($file in [IO.Directory]::GetFiles($folder)) {
    [IO.File]::SetAttributes($file, [IO.FileAttributes]::Normal)
    [IO.File]::Delete($file)
  }
  [IO.Directory]::Delete($folder)
}
if (Test-Path -LiteralPath '__FOLDER__') {
  if ([IO.File]::GetAttributes('__FOLDER__') -band [IO.FileAttributes]::ReparsePoint) { throw '__FOLDER__ is a link: it is left' }
  Remove-Own '__FOLDER__'
}
"""


# The last part of a run's folder name, as new_temp_folder makes it. Only such a name is ever removed.
TEMP_FOLDER_NAME = re.compile(r"\d{8}-\d{6}-\d+-[0-9a-f]{6}", re.ASCII)


def new_temp_folder(root=TEMP_ROOT):
    """The name of a folder no run has had: a start creates it, and refuses one that holds anything."""
    return f"{root}\\{strftime('%Y%m%d-%H%M%S')}-{os.getpid()}-{token_hex(3)}"


def count_icons(folder):
    return int(ps(COUNT_ICONS.replace("__FOLDER__", folder.replace("'", "''")).replace("__PATTERN__", TEMP_NAME)))


def remove_temp(folder, root=TEMP_ROOT):
    """Removes a run's own temporary folder, only ever one directly under the root and named as a run names it, and says how
    many icons it held. Only call it once the SolidWorks that used it has ended. A link inside it is removed, not followed;
    a folder that is itself a link is left."""
    parent, _, name = folder.rpartition("\\")
    require(parent.lower() == root.lower() and TEMP_FOLDER_NAME.fullmatch(name), f"{folder} is not a run's folder under {root}: it is left")
    icons = count_icons(folder)
    ps(REMOVE_TEMP.replace("__FOLDER__", folder.replace("'", "''")))
    return icons


def temp_of(pid, ticks, folder=STARTED):
    """The temporary folder of a SolidWorks a run started, from its record; None for any other."""
    return ps(f"Get-Content -LiteralPath '{folder}\\{pid}-{ticks}' -Encoding UTF8 -ErrorAction SilentlyContinue; exit 0") or None


def temp_environment(folder):
    """This process's environment for a Windows process started from WSL, with TEMP and TMP the given Windows folder: the
    bridge and the worker it starts must see the temporary folder their SolidWorks sees (virtual parts are looked for in
    it). WSLENV is what carries a variable over."""
    shared = [entry for entry in os.environ.get("WSLENV", "").split(":") if entry and entry.split("/")[0] not in ("TEMP", "TMP")]
    return dict(os.environ, TEMP=folder, TMP=folder, WSLENV=":".join([*shared, "TEMP", "TMP"]))


def ends_itself(seconds):
    """Put before a script whose call may block for ever: its PowerShell then ends itself, as a timeout here only ends the
    WSL side of it."""
    return ("Add-Type -TypeDefinition 'public static class Fuse { public static void Light(int ms) { var t = "
            "new System.Threading.Thread(() => { System.Threading.Thread.Sleep(ms); "
            "System.Diagnostics.Process.GetCurrentProcess().Kill(); }); t.IsBackground = true; t.Start(); } }'\n"
            f"[Fuse]::Light({int(seconds * 1000)})\n")


def quoted(values):
    return ",".join("'" + value.replace("'", "''") + "'" for value in values)


def major_of(year):
    """The first part of the file version of that year's SLDWORKS.exe: 34 for 2026."""
    return int(year) - 1992


def start_disposable(exe, major, temp, command=None, name="SLDWORKS", folder=STARTED, limit=TEMP_LIMIT):
    """Starts a SolidWorks of the run's own, with "temp" (new_temp_folder) as its temporary folder, and records it, or fails
    saying why not. The executable's file version must be the asked one. Tests replace all but the first three."""
    script = (START_SOLIDWORKS.replace("__COMMAND__", (command or f'"{exe}"').replace("'", "''"))
              .replace("__WORKING__", exe.rsplit("\\", 1)[0]).replace("__NAME__", name).replace("__FOLDER__", folder).replace("__TEMP__", temp.replace("'", "''")).replace("__LIMIT__", str(limit))
              .replace("__EXE__", exe.replace("'", "''")).replace("__MAJOR__", str(major)).replace("__PATTERN__", TEMP_NAME))
    answer = json.loads(ps(script))
    running = answer.get("running")
    if running:
        ours = [str(one["pid"]) for one in running if one["ours"]]
        others = [str(one["pid"]) for one in running if not one["ours"]]
        reasons = []
        if ours:
            reasons.append(f"A disposable SolidWorks of an earlier run is still running (PID {', '.join(ours)}). Close it by hand "
                           "once it has finished loading.")
        if others:
            reasons.append(f"A SolidWorks no run started is running (PID {', '.join(others)}), possibly yours. No run touches it; "
                           "close it yourself when you are done with it.")
        raise Failed(" ".join(reasons) + " Nothing is started beside it.")
    if answer.get("major") is not None:
        raise Failed(f"{exe} is file version {answer['major']}, not the {major} asked for. Nothing is started.")
    if answer.get("temporary"):
        raise Failed(f"The run's own temporary folder {answer['folder']} already holds {answer['temporary']} of CAM's swt*.tmp files; "
                     "once all 65,535 names are used, every start loops for ever. Nothing is started: a run takes a new folder.")
    if answer.get("used"):
        raise Failed(f"The run's temporary folder {answer['used']} is not empty. Nothing is started: a run takes a new folder.")
    return answer["pid"], answer["ticks"]


def close_solidworks(pid, ticks, roots, titles=(), wait=600, settle=SETTLE_SECONDS, pause=2, lookup=LOOKUP,
                     idle_window=IDLE_WINDOW, folder=STARTED, measured=None):
    """Ends a SolidWorks a run started, as CLOSE_SOLIDWORKS says, and answers how. What was measured of its idle time is
    added to "measured". Tests replace all but the first four."""
    script = (CLOSE_SOLIDWORKS.replace("__LOOKUP__", lookup).replace("__IDLE_WINDOW__", idle_window)
              .replace("__ROOTS__", quoted(root.rstrip("\\") for root in roots)).replace("__TITLES__", quoted(titles))
              .replace("__WAIT__", str(wait)).replace("__SETTLE__", str(settle)).replace("__PAUSE__", str(pause))
              .replace("__TICKS__", str(ticks)).replace("__PID__", str(pid)).replace("__BUDGET__", str(round(settle * IDLE_CPU, 2))))
    *lines, how = ps(script, timeout=wait + 300).splitlines()
    if measured is not None:
        measured.extend(lines)
    if how in ("gone", "ended"):
        ps(f"Remove-Item -LiteralPath '{folder}\\{pid}-{ticks}' -ErrorAction SilentlyContinue; exit 0")
    return how


def untitled(pid, lookup=LOOKUP):
    return set(json.loads(ps(UNTITLED.replace("__LOOKUP__", lookup).replace("__PID__", str(pid)))) or [])


@contextmanager
def signals_held():
    """A stop signal that arrives inside waits until the block is done, and is then delivered."""
    if current_thread() is not main_thread():
        yield
        return
    numbers = [getattr(signal, name) for name in ("SIGINT", "SIGTERM", "SIGHUP") if hasattr(signal, name)]
    heard = []
    before = [(number, signal.signal(number, lambda received, frame: heard.append(received))) for number in numbers]
    try:
        yield
    finally:
        for number, handler in before:
            signal.signal(number, handler)
        for number in heard[:1]:
            signal.raise_signal(number)


class Failed(Exception):
    pass


def ps(script, timeout=300):
    # A session of its own, so that a Ctrl+C at the terminal stops the script and not a PowerShell halfway through its work.
    result = run([*POWERSHELL, script], capture_output=True, text=True, timeout=timeout, start_new_session=True)
    if result.returncode != 0:
        raise Failed(f"PowerShell failed ({result.returncode}): {result.stderr.strip() or result.stdout.strip()}")
    return result.stdout.strip()


def wsl(path):
    return run(["wslpath", "-u", path], capture_output=True, text=True, check=True).stdout.strip()


def require(condition, message, evidence=None):
    if not condition:
        raise Failed(message + ("" if evidence is None else ": " + json.dumps(evidence)[:4000]))


class Shim:
    """One MCP session through the installed shim."""

    def __init__(self, shim, instance, environment=None):
        self.shim_process = Popen([shim, "--instance", instance, "--caller", "windows"],
                                  stdin=PIPE, stdout=PIPE, text=True, encoding="utf-8", env=environment)
        self.output = Queue()
        self.sequence = 0

        def read():
            for line in self.shim_process.stdout:
                self.output.put(json.loads(line))
            self.output.put(None)

        Thread(target=read, daemon=True).start()
        self.rpc("initialize", dict(protocolVersion="2024-11-05", capabilities={}, clientInfo=dict(name="S11S2Acceptance", version="1")))
        self.shim_process.stdin.write(json.dumps(dict(jsonrpc="2.0", method="notifications/initialized", params={})) + "\n")
        self.shim_process.stdin.flush()

    def rpc(self, method, params, timeout=180):
        self.sequence += 1
        self.shim_process.stdin.write(json.dumps(dict(jsonrpc="2.0", id=self.sequence, method=method, params=params)) + "\n")
        self.shim_process.stdin.flush()
        deadline = monotonic() + timeout
        while True:
            try:
                reply = self.output.get(timeout=max(0.1, deadline - monotonic()))
            except Empty as error:
                raise Failed(f"{method} timed out") from error
            if reply is None:
                raise Failed(f"The shim exited during {method}")
            if reply.get("id") == self.sequence:
                if "error" in reply:
                    raise Failed(f"{method}: {reply['error']}")
                return reply["result"]

    def call(self, name, timeout=300, **arguments):
        deadline = monotonic() + timeout
        result = self.rpc("tools/call", dict(name=name, arguments=arguments), timeout=timeout)
        payload = json.loads(result["content"][0]["text"])
        while payload.get("pending"):
            if monotonic() > deadline:
                raise Failed(f"{name} did not finish")
            result = self.rpc("tools/call", dict(name="sw_change", arguments=dict(id=payload["id"], waitSeconds=10)))
            payload = json.loads(result["content"][0]["text"])
        return payload

    def close(self):
        self.shim_process.stdin.close()
        self.shim_process.wait(timeout=15)


class Run:
    def __init__(self, args):
        self.args = args
        self.local = ps("[Environment]::GetFolderPath('LocalApplicationData')")
        self.instance = args.instance
        self.app = wsl(self.local + rf"\SwAgent-{self.instance}\app")
        self.data = self.local + rf"\SwAgentData-{self.instance}"
        self.shim = wsl(self.data + r"\bin\SwAgent.Shim.exe")
        self.folder = rf"C:\SwAgentSpikes\s11s2\{strftime('%Y%m%d-%H%M%S')}-{args.year}"
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.bridge = None
        self.client = None
        self.sw = None
        self.stopping = True
        self.answered = []
        self.awake = None
        self.attached, self.created, self.temp = False, set(), None
        self.results = {}

    def record(self, event, **fields):
        line = json.dumps(dict(ev=event, at=strftime("%H:%M:%S"), **fields), ensure_ascii=False)
        self.evidence.write(line + "\n")
        self.evidence.flush()
        print(line[:600], flush=True)

    # The laptop sleeps when the display times out; hold the display and system on for the run.
    def keep_awake(self):
        Path(wsl(self.folder) + "/keep-awake.ps1").write_text(KEEP_AWAKE, encoding="utf-8")
        self.awake = int(ps("(Start-Process powershell.exe -WindowStyle Hidden -PassThru -ArgumentList "
                            f"'-NoProfile','-ExecutionPolicy','Bypass','-File','{self.folder}\\keep-awake.ps1').Id"))
        ps(MONITOR_ON)
        self.record("keepAwake.started", pid=self.awake)

    def start_solidworks(self):
        # Per-user options outlive the disposable SolidWorks: compared again in close().
        self.user_options = sw_user_options.read(ps)
        exe = SOLIDWORKS[self.args.year]
        temp = new_temp_folder()
        self.started_wall, self.crash = time(), None
        with signals_held():
            pid, ticks = start_disposable(exe, major_of(self.args.year), temp)
            self.sw, self.temp = (pid, ticks), temp
            self.attached, self.created = False, set()
        self.record("solidworks.started", year=self.args.year, pid=pid, ticks=ticks, exe=exe, temp=temp)
        self.watch_boxes()

    def set_mode(self, mode):
        answer = json.loads(ps(SET_MODE.replace("INSTANCE", self.instance).replace("MODE", mode)))
        self.record("safetyMode.set", mode=mode, answer=answer)
        require(answer.get("ok"), "The safety-mode test command failed", answer)
        status = self.call("sw_status")
        require(status["safetyMode"]["mode"] == mode, "The bridge did not take the mode", status["safetyMode"])
        return status

    def start_bridge(self, mode):
        pid, ticks = self.sw
        self.bridge = Popen([self.app + "/SwAgent.Bridge.exe", "--instance", self.instance, "--test-headless", "--test-commands",
                             "--sw-pid", str(pid), "--test-allow", f"{pid}@{ticks}"], stdin=PIPE, cwd=self.app, env=self.environment())
        sleep(1.5)
        self.open_shim()
        deadline = monotonic() + LOAD_SECONDS
        while monotonic() < deadline:
            status = self.call("sw_status")
            solidworks = status.get("solidWorks") or {}
            if status.get("state") == "ready" and solidworks.get("pid") == pid:
                self.attached = True
                self.record("bridge.attached", revision=solidworks.get("revision"), safetyMode=status.get("safetyMode"))
                return self.set_mode(mode)
            sleep(2)
        raise Failed("The bridge did not attach to the disposable SolidWorks.")

    def watch_boxes(self):
        self.answered = []

        def loop():
            while self.sw and not self.stopping:
                try:
                    self.acknowledge_startup_boxes()
                except Failed:
                    pass
                sleep(2)

        self.stopping = False
        Thread(target=loop, daemon=True).start()

    def acknowledge_startup_boxes(self):
        text = ps(ACKNOWLEDGE.replace("PID", str(self.sw[0])))
        if text:
            boxes = json.loads(text)
            # Unknown boxes are only reported (some #32770 windows are SolidWorks' own panels, not prompts); a prompt that holds
            # the start shows up as a failed attach.
            if boxes != getattr(self, "last_boxes", None):
                self.record("solidworks.startupBoxes", boxes=boxes)
                self.answered += [box for box in boxes if box["acknowledged"]]
            self.last_boxes = boxes

    def stop_bridge(self):
        if self.client:
            self.client.close()
            self.client = None
        if self.bridge:
            ps("$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; "
               f"$quit = [Threading.EventWaitHandle]::OpenExisting('Local\\SwAgent.Bridge.Quit.' + $sid + '-{self.instance}'); "
               "try { [void]$quit.Set() } finally { $quit.Dispose() }")
            self.bridge.wait(timeout=60)
            self.bridge = None

    def environment(self):
        """For the bridge and the shim: the temporary folder of this run's SolidWorks, or none of this run's making."""
        temp = getattr(self, "temp", None)
        return temp_environment(temp) if temp else None

    def open_shim(self):
        self.client = Shim(self.shim, self.instance, self.environment())

    def call(self, name, timeout=300, **arguments):
        # A document the run makes that has no file yet is told from one a person made: by what is there before and after.
        creating = name == "sw_run_snippet" and (arguments.get("newDocument") or "NewDocument" in arguments.get("code", ""))
        before = self.untitled() if creating else None
        try:
            # Before the bridge is up, on a loaded PC, the shim answers sw_status in plain text.
            for _ in range(60 if name == "sw_status" else 0):
                try:
                    return self.client.call(name, timeout=timeout, **arguments)
                except json.JSONDecodeError:
                    sleep(2)
            return self.client.call(name, timeout=timeout, **arguments)
        finally:
            if before is not None:
                self.created |= (self.untitled() or set()) - before

    def untitled(self):
        """Or None where they cannot be read: then nothing is taken for the run's own, and the close leaves SolidWorks."""
        try:
            return untitled(self.sw[0])
        except Exception as error:  # noqa: BLE001 - said in the evidence; the close is what it matters to
            self.record("untitled.unread", error=str(error))
            return None

    def snippet(self, label, code, targets=(), params=None, output=None, timeout=600):
        arguments = dict(code=code, purpose=f"SPEC/11 S2 acceptance: {label}.", effects="unrestricted", targets=list(targets), params=params or {})
        if output:
            arguments["outputFolder"] = output
        result = self.call("sw_run_snippet", timeout=timeout, **arguments)
        self.record("snippet", label=label, result=result)
        return result

    def alive(self):
        return ps(f"[bool](Get-Process -Id {self.sw[0]} -ErrorAction SilentlyContinue)") == "True"

    def application_errors(self):
        pid, ticks = self.sw
        script = (f"$since = [DateTime]::new({ticks}, 'Utc').ToLocalTime(); "
                  "Get-WinEvent -FilterHashtable @{LogName='Application'; ProviderName='Application Error','Application Hang'; StartTime=$since} -ErrorAction SilentlyContinue | "
                  f"Where-Object {{ $_.Message -match 'SLDWORKS' -and $_.Message -match '0x{pid:x}' }} | ForEach-Object {{ $_.TimeCreated.ToString('o') + ' ' + $_.Id }}; exit 0")
        return [line for line in ps(script).splitlines() if line.strip()]

    # Visible dialogs (#32770) of the disposable SolidWorks: a rollback-state message would show here.
    def dialogs(self):
        script = DIALOGS.replace("PID", str(self.sw[0]))
        text = ps(script)
        return [] if not text else (json.loads(text) if text.startswith("[") else [json.loads(text)])

    def bridge_log_dialogs(self):
        logs = Path(wsl(self.data)) / "logs"
        hits = []
        for log in (logs.rglob("*.log*") if logs.is_dir() else []):
            try:
                hits += [line for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if "watchdog.dialogText" in line]
            except OSError:
                pass
        return hits

    def kill_worker(self):
        return ps("Get-CimInstance Win32_Process -Filter \"Name='SwAgent.Host.exe'\" | "
                  f"Where-Object {{ $_.CommandLine -match '{self.instance}' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force; $_.ProcessId }}")

    def sha(self, windows_path):
        return hashlib.sha256(Path(wsl(windows_path)).read_bytes()).hexdigest()

    def record_crash(self, pid):
        """A SolidWorks that went away on its own: the module+offset of its newest crash dump, and a copy of the dump."""
        try:
            sleep(10)  # SolidWorks is still writing the dump
            since = getattr(self, "started_wall", 0) - 60
            self.crash = sw_crash.find(wsl(self.local + r"\SolidWorks"), pid, since, copy_to=wsl(self.folder))
            self.record("solidworks.crash", pid=pid, fault=self.crash)
        except Exception as error:  # noqa: BLE001 - cleanup reports and goes on
            self.record("cleanup.crashRecordFailed", error=str(error))

    def remove_temp(self, how):
        """The run's temporary folder, once its SolidWorks is known to have ended; else it stays, and is named."""
        temp = getattr(self, "temp", None)
        if not temp:
            return
        try:
            if how in ("gone", "ended"):
                self.record("temporary.removed", folder=temp, icons=remove_temp(temp))
            else:
                self.record("temporary.left", folder=temp, why="its SolidWorks has not ended")
        except Exception as error:  # noqa: BLE001 - it stays, and said so
            self.record("temporary.left", folder=temp, why=str(error))

    def close(self):
        """Cleans up, every step whatever the others do; fails, naming the process, if its SolidWorks is left running."""
        with signals_held():
            left = None
            try:
                self.stop_bridge()
            except Exception as error:  # noqa: BLE001 - cleanup reports and goes on
                self.record("cleanup.bridgeStopFailed", error=str(error))
            if self.sw and not self.args.keep_solidworks:
                # The start-up boxes go on being answered meanwhile: a slow start may still ask.
                pid = self.sw[0]
                wait = 600 if self.attached else LOAD_SECONDS
                print(f"Ending SolidWorks PID {pid}: it is waited for, up to {wait // 60} min, until it has loaded and is idle. It is "
                      "not ended before that; do not end it while it starts.", flush=True)
                measured = []
                try:
                    roots = [self.folder, self.data] + ([self.args.fixtures] if getattr(self.args, "fixtures", None) else [])
                    how = close_solidworks(*self.sw, roots, self.created, wait=wait, measured=measured)
                except Exception as error:  # noqa: BLE001 - it is then left running, and said so
                    how = f"left: {error}"
                if how in ("gone", "ended"):
                    self.record("solidworks.stopped", pid=pid, how=how, measured=measured)
                    if how == "gone":
                        # Only this run's close ends it, so one already gone has faulted, or a person closed it.
                        self.record_crash(pid)
                else:
                    left = f"SolidWorks PID {pid} is left running ({how.removeprefix('left: ')}). Close it by hand once it has " \
                           "finished loading; never end it while it starts."
                    self.record("solidworks.leftRunning", pid=pid, why=how, measured=measured)
                self.remove_temp(how)
            elif self.sw:
                self.record("temporary.left", folder=getattr(self, "temp", None), why="its SolidWorks is kept running")
            self.stopping = True
            try:
                if self.awake:
                    ps(f"Stop-Process -Id {self.awake} -Force -ErrorAction SilentlyContinue")
                    self.record("keepAwake.stopped")
                before = getattr(self, "user_options", None)
                lines = sw_user_options.changed(before, sw_user_options.read(ps)) if before is not None else []
                for line in lines:
                    self.record("userOptions.changed", change=line)
            except Exception as error:  # noqa: BLE001 - cleanup reports and goes on
                self.record("cleanup.failed", error=str(error))
            self.evidence.close()
            if left:
                raise Failed(left)
        require(not lines, "The run left a per-user SolidWorks option changed; set it back in SolidWorks", lines)


DIALOGS = r"""
Add-Type -Namespace W -Name D -MemberDefinition @'
public delegate bool Cb(System.IntPtr h, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumWindows(Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint p);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
'@
$found = New-Object System.Collections.ArrayList
$cb = [W.D+Cb]{ param($h, $l)
  $p = 0; [void][W.D]::GetWindowThreadProcessId($h, [ref]$p)
  if ($p -eq PID -and [W.D]::IsWindowVisible($h)) {
    $c = New-Object System.Text.StringBuilder 256; [void][W.D]::GetClassName($h, $c, 256)
    if ($c.ToString() -eq '#32770') { $t = New-Object System.Text.StringBuilder 512; [void][W.D]::GetWindowText($h, $t, 512); [void]$found.Add($t.ToString()) }
  }
  return $true }
[void][W.D]::EnumWindows($cb, [IntPtr]::Zero)
if ($found.Count -gt 0) { ConvertTo-Json -InputObject @($found) -Compress }
"""

# Single-OK start-up boxes of a SolidWorks this runner started (SPEC/11 §14 lets SW-Agent's own tooling acknowledge
# these on its own processes): the journal box a second session shows, and the toolbar message. Anything else is reported.
# A thread runs this every two seconds for the whole run; what it answered is in the evidence (solidworks.startupBoxes).
ACKNOWLEDGE = r"""
Add-Type -Namespace WA -Name D -MemberDefinition @'
public delegate bool Cb(System.IntPtr h, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumWindows(Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumChildWindows(System.IntPtr p, Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint p);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr SendMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
'@
function Text($h) { $t = New-Object System.Text.StringBuilder 2048; [void][WA.D]::GetWindowText($h, $t, 2048); $t.ToString() }
function Class($h) { $c = New-Object System.Text.StringBuilder 256; [void][WA.D]::GetClassName($h, $c, 256); $c.ToString() }
$boxes = New-Object System.Collections.ArrayList
$cb = [WA.D+Cb]{ param($h, $l)
  $p = 0; [void][WA.D]::GetWindowThreadProcessId($h, [ref]$p)
  if ($p -eq PID -and [WA.D]::IsWindowVisible($h) -and (Class $h) -eq '#32770') { [void]$boxes.Add($h) }
  return $true }
[void][WA.D]::EnumWindows($cb, [IntPtr]::Zero)
$out = New-Object System.Collections.ArrayList
foreach ($box in $boxes) {
  $buttons = New-Object System.Collections.ArrayList; $texts = New-Object System.Collections.ArrayList
  $kids = [WA.D+Cb]{ param($h, $l)
    if ([WA.D]::IsWindowVisible($h)) { if ((Class $h) -eq 'Button') { [void]$buttons.Add($h) } elseif ((Text $h).Length -gt 0) { [void]$texts.Add((Text $h)) } }
    return $true }
  [void][WA.D]::EnumChildWindows($box, $kids, [IntPtr]::Zero)
  $message = ($texts -join ' ')
  $known = $message -match 'A journal file could not be created|Toolbar information is inconsistent'
  $acknowledged = $false
  if ($known -and $buttons.Count -eq 1 -and (Text $buttons[0]) -eq 'OK') { [void][WA.D]::SendMessage($buttons[0], 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero); $acknowledged = $true }
  # 2026's CAM add-in asks before a dirty document closes; the user's answer here is No (the live copy keeps the state).
  $no = @($buttons | Where-Object { (Text $_) -eq '&No' })
  if ((Text $box) -eq 'SOLIDWORKS CAM Warning' -and $message -match '^Save changes to ' -and $no.Count -eq 1) { [void][WA.D]::SendMessage($no[0], 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero); $acknowledged = $true }
  # SolidWorks asks this at a start that follows one ended during its CAM add-in's load. Only ever "Yes": "No" would disable the
  # user's add-in.
  $cam = @($buttons | Where-Object { (Text $_) -like '&Yes, continue to load SOLIDWORKS CAM*' })
  if ($cam.Count -eq 1) { [void][WA.D]::SendMessage($cam[0], 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero); $acknowledged = $true }
  [void]$out.Add(@{ caption = (Text $box); text = $message; buttons = @($buttons | ForEach-Object { Text $_ }); acknowledged = $acknowledged })
}
if ($out.Count -gt 0) { ConvertTo-Json -InputObject @($out) -Compress -Depth 4 }
"""

# The Debug test command safety-mode (SPEC/11 §5.1 item 8) over the instance's agent pipe, as the tray would set the mode.
SET_MODE = r"""
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-INSTANCE", 'InOut', 'Asynchronous')
$pipe.Connect(5000)
$utf8 = New-Object System.Text.UTF8Encoding $false
$reader = [IO.StreamReader]::new($pipe)
function Send($line) { $bytes = $utf8.GetBytes($line + [char]10); $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush() }
Send ((@{ role = 'test'; protocol = 2; client = 'S11S2Acceptance'; sessionId = [Guid]::NewGuid().ToString() }) | ConvertTo-Json -Compress)
[void]$reader.ReadLine()
Send 'safety-mode MODE'
$reader.ReadLine()
$pipe.Dispose()
"""

OPEN = r'''
int errors = 0, warnings = 0;
var path = ctx.Params.GetString("path");
var type = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
var doc = ctx.Sw.OpenDoc6(path, type, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"OpenDoc6 failed ({errors}).");
ctx.SetResult(new { title = doc.GetTitle(), errors, warnings });
'''

ADD_COMPONENT = r'''
int errors = 0, warnings = 0;
var part = ctx.Params.GetString("part");
var opened = ctx.Sw.OpenDoc6(part, 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("The second part did not open.");
var assembly = (AssemblyDoc)ctx.Document!;
ctx.Sw.ActivateDoc3(((ModelDoc2)assembly).GetTitle(), true, 0, ref errors);
var component = assembly.AddComponent5(part, 0, "", false, "", 0.1, 0, 0) ?? throw new InvalidOperationException("AddComponent5 added nothing.");
// The part stays open: closing it would let 2026's CAM add-in ask whether to save it (a modal SW-Agent reports, never answers).
var doc = (ModelDoc2)assembly;
doc.EditRebuild3();
var saved = doc.Save3(1, ref errors, ref warnings);
ctx.SetResult(new { component = component.Name2, saved, errors, components = ((object[])assembly.GetComponents(true)).Length });
'''

# The #12 case: an existing driving sketch dimension of a part the open assembly loads hidden.
SKETCH_DIMENSION = r'''
var doc = ctx.Document ?? throw new InvalidOperationException("The hidden part is not open.");
Dimension? found = null;
string? name = null, owner = null;
// Absorbed sketches are sub-features of the feature that consumes them.
var features = new List<Feature>();
for (var feature = (Feature)doc.FirstFeature(); feature != null; feature = (Feature)feature.GetNextFeature())
{
    features.Add(feature);
    for (var sub = (Feature?)feature.GetFirstSubFeature(); sub != null; sub = (Feature?)sub.GetNextSubFeature()) features.Add(sub);
}
// A sketch dimension first (the #12 report), else the first driving dimension of any feature; the result says which.
foreach (var sketchOnly in new[] { true, false })
{
    foreach (var feature in features)
    {
        if (sketchOnly && feature.GetTypeName2() != "ProfileFeature") continue;
        var display = (DisplayDimension?)feature.GetFirstDisplayDimension();
        if (display == null) continue;
        found = display.GetDimension2(0);
        name = found.FullName;
        owner = feature.Name + ":" + feature.GetTypeName2();
        break;
    }
    if (found != null) break;
}
if (found == null) throw new InvalidOperationException("No dimension in " + string.Join(", ", features.Where(f => !f.GetTypeName2().EndsWith("Folder")).Select(f => f.Name + ":" + f.GetTypeName2())));
var before = found.SystemValue;
found.SystemValue = before + 0.002;
var rebuilt = doc.EditRebuild3();
ctx.SetResult(new { name, owner, before, after = found.SystemValue, rebuilt, visible = doc.Visible });
'''

FIRST_DIMENSION = r'''
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
for (var feature = (Feature)doc.FirstFeature(); feature != null; feature = (Feature)feature.GetNextFeature())
{
    var display = (DisplayDimension?)feature.GetFirstDisplayDimension();
    if (display != null) { ctx.SetResult(display.GetDimension2(0).FullName); return; }
}
throw new InvalidOperationException("No dimension.");
'''

DIRTY = r'''
var doc = ctx.Document!;
var dimension = (Dimension)doc.Parameter(ctx.Params.GetString("dimension"));
var before = dimension.SystemValue;
dimension.SystemValue = before + 0.004;
doc.EditRebuild3();
ctx.SetResult(new { before, after = dimension.SystemValue, dirty = doc.GetSaveFlag() });
'''

SAVE_THEN_CLOSE = r'''
int errors = 0, warnings = 0;
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path")) ?? throw new InvalidOperationException("The bystander is not open.");
var title = doc.GetTitle();
var saved = doc.Save3(1, ref errors, ref warnings);
var stillDirty = doc.GetSaveFlag();
ctx.Sw.CloseDoc(title);
ctx.SetResult(new { saved, errors, warnings, stillDirty });
'''

READ_COPY = r'''
int errors = 0, warnings = 0;
var doc = ctx.Sw.OpenDoc6(ctx.Params.GetString("copy"), 1, 3, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"The copy did not open ({errors}).");
var value = ((Dimension)doc.Parameter(ctx.Params.GetString("dimension"))).SystemValue;
var title = doc.GetTitle();
ctx.Sw.CloseDoc(title);
ctx.SetResult(new { value, title });
'''

SPIN = r'''
var until = DateTime.UtcNow.AddSeconds(ctx.Params.GetInt("seconds"));
var turns = 0;
while (DateTime.UtcNow < until) { turns++; _ = ctx.Sw.RevisionNumber(); }
ctx.SetResult(turns);
'''


# The legacy routes' fixed bodies (SwAgent.Core.Ipc.LivePartDimensionEdit and UntitledPartFirstSave).
LIVE_EDIT_CODE = ('Kit.Docs.EditOpenPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, '
                  'ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } });')
LIVE_SAVE_CODE = 'Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);'
FIRST_SAVE_CODE = 'Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("untitledTitle"), ctx.Params.GetFile("destination"));'

BUILD_FIXTURES = r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
var partTemplate = ctx.Sw.GetUserPreferenceStringValue(8);
var assemblyTemplate = ctx.Sw.GetUserPreferenceStringValue(9);
var made = new List<string>();
foreach (var (name, depth) in new[] { ("veto-a", 0.012), ("veto-b", 0.020), ("veto-c", 0.041) })
{
    var part = (ModelDoc2)ctx.Sw.NewDocument(partTemplate, 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.04, 0.02, 0);
    part.SketchManager.InsertSketch(true);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, depth, 0, false, false, false, false, 0, 0, false, false, false, false,
        true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    var path = System.IO.Path.Combine(folder, name + ".SLDPRT");
    if (!part.Extension.SaveAs3(path, 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{name} was not saved ({errors}).");
    made.Add(path);
    if (name != "veto-c") ctx.Sw.CloseDoc(part.GetTitle());
}
var assembly = (ModelDoc2)ctx.Sw.NewDocument(assemblyTemplate, 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
_ = ((AssemblyDoc)assembly).AddComponent5(made[2], 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("AddComponent5 added nothing.");
var assemblyPath = System.IO.Path.Combine(folder, "veto-asm.SLDASM");
if (!assembly.Extension.SaveAs3(assemblyPath, 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"The assembly was not saved ({errors}).");
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(made.Append(assemblyPath).ToArray());
'''

ASSEMBLY_SAVE = r'''
int errors = 0, warnings = 0;
var assembly = ctx.Document!;
// Silent | SaveReferenced: the assembly saves its dirty components too, which is where the component veto applies.
var saved = assembly.Save3(5, ref errors, ref warnings);
var component = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("component"));
ctx.SetResult(new { saved, errors, componentDirty = component?.GetSaveFlag(), assemblyDirty = assembly.GetSaveFlag() });
'''

SAVE_AS = r'''
int errors = 0, warnings = 0;
var bystander = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("bystander"));
var renamed = ctx.Params.GetString("renamed");
var asNew = bystander.Extension.SaveAs3(renamed, 0, 1, null, null, ref errors, ref warnings);
var renameErrors = errors;
errors = 0;
var clean = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("clean"));
var over = clean.Extension.SaveAs3(ctx.Params.GetString("existing"), 0, 3, null, null, ref errors, ref warnings);
ctx.SetResult(new { asNew, renameErrors, renamedExists = System.IO.File.Exists(renamed), path = bystander.GetPathName(),
    stillDirty = bystander.GetSaveFlag(), over, overErrors = errors });
'''

RUN_SAVE = r'''
int errors = 0;
var bystander = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
ctx.Sw.ActivateDoc3(bystander.GetTitle(), true, 0, ref errors);
var ran = ctx.Sw.RunCommand(2, "");
ctx.SetResult(new { ran, stillDirty = bystander.GetSaveFlag() });
'''

DIRTY_ASSEMBLY = r'''
var assembly = ctx.Document!;
assembly.SetSaveFlag();
ctx.SetResult(assembly.GetSaveFlag());
'''

CLOSE_BY_PATH = r'''
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
var title = doc.GetTitle();
ctx.Sw.CloseDoc(title);
ctx.SetResult(title);
'''

READ_ASSEMBLY_COPY = r'''
int errors = 0, warnings = 0;
var copy = ctx.Sw.OpenDoc6(ctx.Params.GetString("copy"), 2, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"The copy did not open ({errors}).");
var rows = new List<object>();
foreach (Component2 component in (object[])((AssemblyDoc)copy).GetComponents(true))
{
    var model = (ModelDoc2)component.GetModelDoc2();
    var dimension = (Dimension?)model?.Parameter("D1@Boss-Extrude1");
    rows.Add(new { path = component.GetPathName(), value = dimension?.SystemValue });
}
var title = copy.GetTitle();
ctx.Sw.CloseDoc(title);
ctx.SetResult(new { title, rows });
'''

KIT_GRANTS = r'''
var part = ctx.Document!;
var dimension = (Dimension)part.Parameter("D1@Boss-Extrude1");
dimension.SystemValue = dimension.SystemValue + 0.001;
part.EditRebuild3();
var target = ctx.Params.GetFiles("targets")[0];
Kit.Docs.SaveOpenPart(target);
var export = System.IO.Path.Combine(ctx.Params.GetFolder("output"), "kit-export.STEP");
Kit.Docs.Export(target, export);
string? refused = null;
try { Kit.Docs.SaveOpenPart(SwPath.FromString(ctx.Params.GetString("undeclared"))); }
catch (System.IO.IOException error) { refused = error.Message; }
ctx.SetResult(new { dirty = part.GetSaveFlag(), exported = System.IO.File.Exists(export), refused, value = dimension.SystemValue });
'''


def agent(r, label, code, **arguments):
    result = r.call("sw_run_snippet", code=code, purpose=f"SPEC/11 S2 acceptance: {label}.", writeContract="agent-v1",
                    recoveryPolicy="agent-managed", **arguments)
    r.record("agent", label=label, result=result)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("year", choices=sorted(SOLIDWORKS))
    parser.add_argument("--fixtures", required=True, help="Windows folder with veto-a/b/c.SLDPRT and veto-asm.SLDASM saved by 2024")
    parser.add_argument("--build-fixtures", action="store_true", help="Build the fixtures into --fixtures (in a session of their own) and stop")
    parser.add_argument("--instance", default="s11s2")
    parser.add_argument("--cases", nargs="*", default=CASES)
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    r = Run(args)
    if args.build_fixtures:
        build_fixtures(r)
        return
    try:
        r.keep_awake()
        ps(f"Copy-Item -Path '{args.fixtures}\\veto-*.SLD*' -Destination '{r.folder}'")
        files = {name: rf"{r.folder}\{name}" for name in ("veto-a.SLDPRT", "veto-b.SLDPRT", "veto-c.SLDPRT", "veto-asm.SLDASM")}
        # The closed edit refuses a folder with an open assembly, and the first save inventories its whole output folder (which
        # must not hold this runner's open evidence file): each gets a folder of its own.
        ps(f"New-Item -ItemType Directory -Force '{r.folder}\\closed','{r.folder}\\first-save' | Out-Null; "
           f"Copy-Item -Path '{files['veto-a.SLDPRT']}' -Destination '{r.folder}\\closed\\closed-edit.SLDPRT'; "
           f"Copy-Item -Path '{files['veto-a.SLDPRT']}' -Destination '{r.folder}\\live-save.SLDPRT'; "
           f"Copy-Item -Path '{files['veto-b.SLDPRT']}' -Destination '{r.folder}\\overwrite-me.SLDPRT'; "
           f"New-Item -ItemType Directory -Force '{r.folder}\\kit-out' | Out-Null")
        r.record("fixtures", folder=r.folder, files=files)
        r.start_solidworks()
        status = r.start_bridge("auto")
        r.results["revision"] = status["solidWorks"]["revision"]
        r.record("status", safetyMode=status["safetyMode"], approvalPolicy={
            key: (status.get("writeCapabilities") or {}).get(key, {}).get("approvalPolicy") for key in ("closedNativeEdit", "liveEdit", "export")})
        require(status["safetyMode"]["unrestrictedSnippets"] == "available", "Auto must offer unrestricted snippets")

        # Fresh session: open the assembly, then the first job that subscribes its events (#51) makes it two parts.
        opened = r.snippet("open the assembly", OPEN, params=dict(path=files["veto-asm.SLDASM"]))
        require(opened.get("ok"), "The assembly did not open", opened)
        two = r.snippet("add a second part to the assembly", ADD_COMPONENT, targets=[files["veto-asm.SLDASM"]],
                        params=dict(part=files["veto-a.SLDPRT"]))
        require(two.get("ok") and two["result"]["components"] == 2 and two["result"]["saved"], "The two-part assembly was not made", two)
        errors = r.application_errors()
        r.results["issue51"] = dict(alive=r.alive(), applicationErrors=errors)
        r.record("issue51.freshSession", **r.results["issue51"])
        require(r.alive() and not errors, "SolidWorks faulted on the first assembly subscription (#51)", errors)

        for case in args.cases:
            CASE_RUNNERS[case](r, files)

        r.results["applicationErrors"] = r.application_errors()
        r.record("summary", results=r.results, passed=True)
    except Failed as error:
        r.record("summary", results=r.results, passed=False, error=str(error))
        raise SystemExit(f"FAILED: {error}") from error
    finally:
        r.close()


def build_fixtures(r):
    """Three parts (an extrusion each, its depth the D1@Boss-Extrude1 the cases change) and an assembly of veto-c, built and saved
    through an unrestricted snippet in a disposable session of their own, so the acceptance runs start fresh."""
    try:
        r.keep_awake()
        ps(f"New-Item -ItemType Directory -Force '{r.args.fixtures}' | Out-Null")
        r.start_solidworks()
        r.start_bridge("auto")
        built = r.snippet("build the fixtures", BUILD_FIXTURES, params=dict(folder=r.args.fixtures), output=r.args.fixtures)
        require(built.get("ok"), "The fixtures were not built", built)
        r.record("fixtures.built", files=built["result"], changeId=built.get("changeId"))
    finally:
        r.close()


def run_basic(r, files):
    mark, answered = r.bridge_log_dialogs(), len(r.answered)
    result = r.snippet("#12: sketch dimension of a part the assembly loads hidden", SKETCH_DIMENSION, targets=[files["veto-c.SLDPRT"]])
    dirtied = [row["title"] for row in result.get("documents", {}).get("dirtied", [])]
    dialogs, logged = r.dialogs() + r.answered[answered:], [line for line in r.bridge_log_dialogs() if line not in mark]
    health = r.call("sw_query", code="Kit.Read.Health().Select(d => new { d.Title, d.Visible, d.Problems })")
    follow = r.snippet("the assembly stays usable",
                       "var a = (AssemblyDoc)ctx.Document!; ((ModelDoc2)a).EditRebuild3(); ctx.SetResult(((object[])a.GetComponents(true)).Length);",
                       targets=[files["veto-asm.SLDASM"]])
    r.results["auto_unrestricted_basic"] = case = dict(
        ok=result.get("ok"), result=result.get("result"), dirtied=dirtied, healthChanges=result.get("healthChanges"), dialogs=dialogs,
        watchdogDialogText=logged, health=health.get("value"), followUp=follow.get("result"), alive=r.alive(),
        applicationErrors=r.application_errors(), changeId=result.get("changeId"), policy=result.get("policy"))
    r.record("case", name="auto_unrestricted_basic", **case)
    files["basicValue"] = (case["result"] or {}).get("after")
    require(case["ok"] and (case["result"] or {}).get("visible") is False and any("veto-c" in title for title in dirtied),
            "The hidden part was not edited and reported", case)
    require(not case["healthChanges"] and not dialogs and not logged and case["followUp"] == 2 and case["alive"],
            "The edit left a health change, a dialog or an unusable SolidWorks", case)
    require(not any("rolled back" in " ".join(row.get("Problems") or []) for row in health.get("value") or []), "A rollback state appeared", health)


def run_floor(r, files):
    path = files["veto-b.SLDPRT"]
    opened = r.snippet("open the bystander", OPEN, params=dict(path=path))  # already open after the save-as case: OpenDoc6 returns it
    require(opened.get("ok"), "The bystander did not open", opened)
    dimension = r.snippet("find the bystander's dimension", FIRST_DIMENSION, params=dict(path=path))["result"]
    dirty = r.snippet("dirty the bystander", DIRTY, targets=[path], params=dict(dimension=dimension))
    require(dirty.get("ok") and dirty["result"]["dirty"], "The bystander is not dirty", dirty)
    disk_before = r.sha(path)
    result = r.snippet("save then close the dirty bystander", SAVE_THEN_CLOSE, params=dict(path=path))
    breaches = result.get("floorBreached", [])
    vetoed = result.get("vetoedSaves", [])
    first, second = r.call("sw_status"), r.call("sw_status")
    live = next((row.get("earlierState", {}).get("liveCopy") for row in breaches), None)
    copy = r.snippet("open the bystander's live copy", READ_COPY, params=dict(copy=live, dimension=dimension)) if live else {}
    r.results["auto_unrestricted_floor"] = case = dict(
        ok=result.get("ok"), job=result.get("result"), vetoed=vetoed, floorBreached=breaches,
        closed=[row["title"] for row in result.get("documents", {}).get("closed", [])], diskUnchanged=disk_before == r.sha(path),
        statusOnce=[bool(first.get("floorBreaches")), bool(second.get("floorBreaches"))], liveCopy=live,
        copyValue=(copy.get("result") or {}).get("value"), dirtyValue=dirty["result"]["after"], changeId=result.get("changeId"))
    r.record("case", name="auto_unrestricted_floor", **case)
    require(case["ok"] and vetoed and (case["job"] or {}).get("stillDirty") and case["diskUnchanged"], "The bystander's save was not vetoed", case)
    require(any(row.get("ruleId") == "floor-ask.discard-unsaved" for row in breaches) and live, "The close was not reported as floorBreached with a live copy", case)
    require(case["statusOnce"] == [True, False], "sw_status did not show the breach exactly once", case)
    require(case["copyValue"] is not None and abs(case["copyValue"] - case["dirtyValue"]) < 1e-9, "The live copy does not hold the unsaved geometry", case)


def run_approval_skip(r, files):
    # The checked routes refuse while an assembly whose components they cannot inspect is open: close the session's documents
    # first, as declared targets (a target's close is no floor breach).
    closed_all = r.snippet("close the assembly session", "ctx.Sw.CloseAllDocuments(true); ctx.SetResult(ctx.Sw.GetDocumentCount());",
                           targets=[files["veto-asm.SLDASM"], files["veto-a.SLDPRT"], files["veto-c.SLDPRT"]])
    require(closed_all.get("ok") and closed_all["result"] == 0 and not closed_all.get("floorBreached"), "The session did not close cleanly", closed_all)
    live_path = rf"{r.folder}\live-save.SLDPRT"
    r.snippet("open the live-save part", OPEN, params=dict(path=live_path))
    full = r.snippet("find the part's dimension", FIRST_DIMENSION, params=dict(path=live_path))["result"]
    dimension = full.rsplit("@", 1)[0]
    files["dimension"] = dimension

    def live_save(label):
        dirty = r.snippet(f"dirty the live-save part ({label})", DIRTY, targets=[live_path], params=dict(dimension=dimension))
        require(dirty.get("ok") and dirty["result"]["dirty"], "The live-save part is not dirty", dirty)
        return agent(r, f"live save in Auto ({label})", 'Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);', effects="modifies-models",
                     targets=[live_path])

    # The agent-v1 live save (a checked copy for manual recovery, no undo route).
    live = live_save("agent-v1")
    # The legacy live edit and live save have backup undo routes. The edit leaves the part dirty, so undoing it would discard
    # unsaved changes: a floor-ask that Auto still asks, and the headless test bridge has no tray, so it is refused with that rule.
    legacy_params = dict(dimension=dimension, metres=0.0205)
    legacy_edit = r.call("sw_run_snippet", code=LIVE_EDIT_CODE, purpose="SPEC/11 S2 acceptance: legacy live edit in Auto.",
                         effects="edits-open-document", targets=[live_path], params=legacy_params)
    r.record("approvalSkip.legacyEdit", result=legacy_edit)
    floor_ask = r.call("sw_undo_change", changeId=legacy_edit.get("changeId")) if legacy_edit.get("ok") and legacy_edit.get("undo") else {}
    r.record("approvalSkip.floorAskUndo", result=floor_ask)
    # The legacy live save is the tray-confirmed route Auto skips; its undo, with nothing unsaved to lose, is skipped too.
    legacy_save = r.call("sw_run_snippet", code=LIVE_SAVE_CODE, purpose="SPEC/11 S2 acceptance: legacy live save in Auto.",
                         effects="modifies-models", targets=[live_path], params=legacy_params)
    r.record("approvalSkip.legacySave", result=legacy_save)
    live_undo = r.call("sw_undo_change", changeId=legacy_save.get("changeId")) if legacy_save.get("ok") and legacy_save.get("undo") else {}
    r.record("approvalSkip.liveUndo", result=live_undo)
    closed = rf"{r.folder}\closed\closed-edit.SLDPRT"
    before = r.sha(closed)
    edit = agent(r, "closed native edit in Auto", f'var d = (Dimension)ctx.Document!.Parameter("{dimension}"); d.SystemValue = d.SystemValue + 0.003; '
                 'ctx.Document.EditRebuild3(); Kit.Docs.SaveNativePart(ctx.Document);', effects="modifies-models", targets=[closed])
    edited = r.sha(closed)
    undo = r.call("sw_undo_change", changeId=edit.get("changeId")) if edit.get("ok") else {}
    r.record("approvalSkip.undo", result=undo)
    created = agent(r, "untitled part for first save", "ctx.SetResult(ctx.Document!.GetTitle());", effects="edits-open-document", newDocument="part")
    title = created.get("result")
    first = agent(r, "first save in Auto",
                  'Kit.Docs.FirstSaveOpenPart(ctx.Document!.GetTitle(), Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));',
                  effects="writes-new-files", targets=[f"doc:{title}"], outputFolder=rf"{r.folder}\first-save", params=dict(fileName="first-save.SLDPRT"))
    # Closing an owned untitled part whose unsaved state is the agent's own creation is not a floor-ask: Auto skips the cleanup's
    # confirmation and the route keeps a verified checked copy. Recorded as evidence of that boundary.
    dirty_created = agent(r, "untitled part with unsaved changes", "ctx.Document!.SetSaveFlag(); ctx.SetResult(ctx.Document.GetTitle());",
                          effects="edits-open-document", newDocument="part")
    artifact = next((item.get("artifactRef") for item in dirty_created.get("artifacts") or []), None)
    floor_cleanup = r.call("sw_cleanup_change", changeId=dirty_created.get("changeId"), artifactRefs=[artifact]) if artifact else {}
    r.record("approvalSkip.floorAskCleanup", result=floor_cleanup)
    # The legacy first save of a user's untitled part is the tray-confirmed route with an undo.
    untitled = r.snippet("a user's untitled part", "var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0); ctx.SetResult(part.GetTitle());")
    legacy_first = r.call("sw_run_snippet", code=FIRST_SAVE_CODE, purpose="SPEC/11 S2 acceptance: legacy first save in Auto.",
                          effects="writes-new-files", targets=[f"doc:{untitled.get('result')}"], outputFolder=rf"{r.folder}\first-save",
                          params=dict(fileName="legacy-first-save.SLDPRT"))
    r.record("approvalSkip.legacyFirstSave", result=legacy_first)
    first_undo = r.call("sw_undo_change", changeId=legacy_first.get("changeId")) if legacy_first.get("ok") and legacy_first.get("undo") else {}
    r.record("approvalSkip.firstSaveUndo", result=first_undo)
    # Closed native edits need service STEP provenance on 2026 SP1.1 (phaseE-service-step.md): unavailable there in any mode, as
    # a legacy route can be on a revision it was not verified on.
    def route_unavailable(result):
        error = result.get("error") or {}
        return not result.get("ok") and ("Approval cannot make this route available" in error.get("message", "") or error.get("ruleClass") == "revision")

    unavailable = route_unavailable(edit)
    candidates = dict(liveSave=live, firstSave=first, legacyLiveSave=legacy_save, legacyFirstSave=legacy_first, closedEdit=edit)
    writes = {name: result for name, result in candidates.items() if not route_unavailable(result)}
    unavailable_routes = {name: (result.get("error") or {}).get("message") for name, result in candidates.items() if route_unavailable(result)}
    undos = {name: result for name, result in {"legacyLiveSave": live_undo, "legacyFirstSave": first_undo, "closedEdit": undo}.items()
             if name in writes}
    r.results["auto_approval_skip"] = case = dict(
        unavailableRoutes=unavailable_routes,
        ok={name: result.get("ok") for name, result in writes.items()},
        consents={name: (result.get("policy") or {}).get("consent") for name, result in writes.items()},
        undoAvailable={name: result.get("undo") for name, result in writes.items()},
        undos={name: dict(ok=result.get("ok"), outcome=result.get("outcome"), consent=(result.get("policy") or {}).get("consent"),
                          changeId=result.get("changeId"), error=(result.get("error") or {}).get("message")) for name, result in undos.items()},
        floorAskUndo=dict(code=(floor_ask.get("error") or {}).get("code"), ruleId=(floor_ask.get("error") or {}).get("ruleId"),
                          message=(floor_ask.get("error") or {}).get("message"), changeId=floor_ask.get("changeId")),
        ownedCleanup=dict(ok=floor_cleanup.get("ok"), consent=(floor_cleanup.get("policy") or {}).get("consent"),
                          checkedCopy=(floor_cleanup.get("checkpoint") or {}).get("copyPath"), changeId=floor_cleanup.get("changeId")),
        closedChanged=edited != before, closedRestored=r.sha(closed) == before,
        backups={name: result.get("backupDir") for name, result in writes.items()},
        changeIds={name: result.get("changeId") for name, result in writes.items()})
    r.record("case", name="auto_approval_skip", **case)
    require(all(case["ok"].values()) and set(case["consents"].values()) == {"mode-skipped"} and case["closedRestored"],
            "The approval skip did not verify", case)
    require(all(item["ok"] and item["consent"] == "mode-skipped" for name, item in case["undos"].items() if writes[name].get("undo")),
            "An undo after an approval skip did not restore without a confirmation", case)
    require(route_unavailable(legacy_edit) or
            (legacy_edit.get("ok") and legacy_edit.get("undo") and case["floorAskUndo"]["ruleId"] == "floor-ask.discard-unsaved"),
            "A restore that would discard unsaved changes was not held as a floor-ask in Auto", case)
    require(unavailable or case["closedChanged"], "The closed edit did not change the part", case)


def run_component_veto(r, files):
    component = files["veto-c.SLDPRT"]
    disk_before = r.sha(component)
    result = r.snippet("assembly save with a dirty hidden component that is not a target", ASSEMBLY_SAVE,
                       targets=[files["veto-asm.SLDASM"]], params=dict(component=component))
    vetoed = [row for row in result.get("vetoedSaves", []) if (row.get("path") or "").lower() == component.lower()]
    r.results["auto_unrestricted_component_veto"] = case = dict(
        ok=result.get("ok"), job=result.get("result"), vetoed=vetoed, diskUnchanged=disk_before == r.sha(component),
        breaches=result.get("floorBreached"), changeId=result.get("changeId"))
    r.record("case", name="auto_unrestricted_component_veto", **case)
    require(case["ok"] and vetoed and (case["job"] or {}).get("componentDirty") and case["diskUnchanged"] and not case["breaches"],
            "The component's save was not vetoed during the assembly save", case)


def run_saveas_veto(r, files):
    bystander = files["veto-b.SLDPRT"]
    opened = r.snippet("open the save-as bystander", OPEN, params=dict(path=bystander))
    require(opened.get("ok"), "The bystander did not open", opened)
    dimension = r.snippet("find the bystander's dimension", FIRST_DIMENSION, params=dict(path=bystander))["result"]
    dirty = r.snippet("dirty the save-as bystander", DIRTY, targets=[bystander], params=dict(dimension=dimension))
    require(dirty.get("ok") and dirty["result"]["dirty"], "The bystander is not dirty", dirty)
    existing = rf"{r.folder}\overwrite-me.SLDPRT"
    renamed = rf"{r.folder}\renamed-bystander.SLDPRT"
    existing_before, bystander_before = r.sha(existing), r.sha(bystander)
    result = r.snippet("save-as of a dirty bystander and a save-as copy over an undeclared file", SAVE_AS,
                       params=dict(bystander=bystander, renamed=renamed, clean=files["veto-a.SLDPRT"], existing=existing))
    command = r.snippet("RunCommand(swCommands_Save) on the dirty bystander", RUN_SAVE, params=dict(path=bystander))
    kinds = sorted((row["call"], row["ruleId"]) for row in result.get("vetoedSaves", []))
    r.results["auto_unrestricted_saveas_veto"] = case = dict(
        ok=result.get("ok"), job=result.get("result"), vetoed=kinds, existingUnchanged=existing_before == r.sha(existing),
        commandOk=command.get("ok"), command=command.get("result"), commandVetoed=[row["call"] for row in command.get("vetoedSaves", [])],
        bystanderUnchanged=bystander_before == r.sha(bystander), changeIds=[result.get("changeId"), command.get("changeId")])
    r.record("case", name="auto_unrestricted_saveas_veto", **case)
    job = case["job"] or {}
    require(case["ok"] and not job.get("renamedExists") and job.get("stillDirty") and (job.get("path") or "").lower() == bystander.lower()
            and ("save-as", "floor.save-writes-bystanders") in kinds, "The dirty bystander's save-as was not vetoed", case)
    require(("save-as", "floor.overwrite-undeclared") in kinds and case["existingUnchanged"], "The save-as over an undeclared file was not vetoed", case)
    require(case["commandOk"] and "save" in case["commandVetoed"] and (case["command"] or {}).get("stillDirty") and case["bystanderUnchanged"],
            "RunCommand(swCommands_Save) was not vetoed", case)


def run_assembly_copy(r, files):
    assembly, component = files["veto-asm.SLDASM"], files["veto-c.SLDPRT"]
    dirty = r.snippet("dirty the assembly", DIRTY_ASSEMBLY, targets=[assembly])
    require(dirty.get("ok") and dirty["result"] is True, "The assembly is not dirty", dirty)
    component_before = r.sha(component)
    result = r.snippet("close the dirty assembly with its dirty hidden component", CLOSE_BY_PATH, params=dict(path=assembly))
    breaches = {(row.get("path") or "").lower(): row for row in result.get("floorBreached", [])}
    assembly_row = breaches.get(assembly.lower()) or {}
    references = (assembly_row.get("earlierState") or {}).get("references") or []
    copy = (assembly_row.get("earlierState") or {}).get("liveCopy")
    read = r.snippet("open the assembly's live copy", READ_ASSEMBLY_COPY, params=dict(copy=copy)) if copy else {}
    rows = (read.get("result") or {}).get("rows") or []
    copied = next((row for row in rows if "\\live\\" in (row.get("path") or "").lower() and "veto-c" in row["path"].lower()), None)
    r.results["auto_unrestricted_assembly_copy"] = case = dict(
        ok=result.get("ok"), breached=sorted(breaches), liveCopy=copy, references=references, componentRows=rows,
        componentValue=(copied or {}).get("value"), dirtyValue=files.get("basicValue"), componentDiskUnchanged=component_before == r.sha(component),
        openCopies=result.get("openCopies"), changeId=result.get("changeId"), readChangeId=read.get("changeId"))
    r.record("case", name="auto_unrestricted_assembly_copy", **case)
    require(case["ok"] and assembly.lower() in breaches and component.lower() in breaches, "The closes were not reported as breaches", case)
    require(copy and any(item.get("repointed") and item["original"].lower() == component.lower() for item in references),
            "The assembly copy was not repointed to its component's copy", case)
    require(copied is not None and case["dirtyValue"] is not None and abs(copied["value"] - case["dirtyValue"]) < 1e-9 and case["componentDiskUnchanged"],
            "The assembly copy does not open with the component's unsaved geometry", case)


def run_kit(r, files):
    live_path = rf"{r.folder}\live-save.SLDPRT"
    output = rf"{r.folder}\kit-out"
    before = r.sha(live_path)
    result = r.snippet("Kit saves and exports inside an unrestricted snippet", KIT_GRANTS, targets=[live_path], output=output,
                       params=dict(undeclared=files["veto-b.SLDPRT"]))
    kinds = [finding.get("kind") for finding in result.get("findings", [])]
    r.results["auto_unrestricted_kit"] = case = dict(ok=result.get("ok"), job=result.get("result"), findings=kinds,
                                                    written=before != r.sha(live_path), changeId=result.get("changeId"))
    r.record("case", name="auto_unrestricted_kit", **case)
    job = case["job"] or {}
    require(case["ok"] and job.get("dirty") is False and job.get("exported") and job.get("refused") and case["written"]
            and "kitSave" in kinds and "kitExport" in kinds, "The Kit grants did not save, export and refuse as scoped", case)


def run_interrupted(r, files):
    holder = {}

    def submit():
        try:
            holder["result"] = r.call("sw_run_snippet", timeout=900, code=SPIN, purpose="SPEC/11 S2 acceptance: interrupted.",
                                      effects="unrestricted", params=dict(seconds=120))
        except Failed as error:
            holder["error"] = str(error)

    thread = Thread(target=submit, daemon=True)
    thread.start()
    # A second session watches the write slot; the kill comes once the change is acting.
    watcher = Shim(r.shim, r.instance)
    deadline = monotonic() + 120
    slot = None
    while monotonic() < deadline:
        sleep(1)
        slot = watcher.call("sw_status").get("writeChange")
        if slot and slot.get("stage") == "acting":
            break
    killed = r.kill_worker()
    r.record("interrupted.killed", workers=killed, slot=slot)
    thread.join(timeout=600)
    watcher.close()
    result = holder.get("result", {})
    deadline = monotonic() + 300
    status = {}
    while monotonic() < deadline:
        status = r.call("sw_status")
        if status.get("state") == "ready" and not status.get("writeChange"):
            break
        sleep(2)
    again = r.snippet("the write slot is free after reattach", "ctx.SetResult(ctx.Sw.RevisionNumber());")
    r.results["auto_unrestricted_interrupted"] = case = dict(
        outcome=result.get("outcome"), error=result.get("error") or holder.get("error"), copies=result.get("copies"),
        recoveryLevel=(result.get("policy") or {}).get("recoveryLevel"), changeId=result.get("changeId"), slotFree=not status.get("writeChange"),
        nextOk=again.get("ok"), health=status.get("health"))
    r.record("case", name="auto_unrestricted_interrupted", **case)
    require(case["outcome"] == "partial" and case["copies"] and case["slotFree"] and case["nextOk"],
            "The interrupted change did not end partial with its copies", case)


def run_guarded(r, files):
    r.set_mode("guarded")
    result = r.call("sw_run_snippet", code="ctx.SetResult(1);", purpose="SPEC/11 S2 acceptance: Guarded refusal.", effects="unrestricted",
                    targets=[files["veto-asm.SLDASM"]])
    error = result.get("error", {})
    r.results["guarded_unrestricted"] = case = dict(code=error.get("code"), ruleId=error.get("ruleId"), ruleClass=error.get("ruleClass"),
                                                    overridable=error.get("overridable"), nextStep=error.get("nextStep"), changeId=result.get("changeId"))
    r.record("case", name="guarded_unrestricted", **case)
    require(case["ruleId"] == "mode.unrestricted" and case["overridable"] is True and case["code"] == "preflight_failed" and not case["changeId"],
            "Guarded did not refuse before admission", case)


CASE_RUNNERS = {
    "auto_unrestricted_basic": run_basic,
    "auto_unrestricted_component_veto": run_component_veto,
    "auto_unrestricted_saveas_veto": run_saveas_veto,
    "auto_unrestricted_assembly_copy": run_assembly_copy,
    "auto_unrestricted_kit": run_kit,
    "auto_unrestricted_floor": run_floor,
    "auto_approval_skip": run_approval_skip,
    "auto_unrestricted_interrupted": run_interrupted,
    "guarded_unrestricted": run_guarded,
}


if __name__ == "__main__":
    main()
