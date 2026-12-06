using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Win32.Windows;

/// <summary>A desktop on the current interactive window station created without changing the input desktop.</summary>
public sealed class PrivateDesktop : IDisposable
{
    private const uint ReadObjects = 0x0001;
    private const uint CreateWindow = 0x0002;
    private const string Station = "WinSta0";
    private const string Prefix = "SwAgentStudy-";
    private readonly DesktopHandle _handle;

    private PrivateDesktop(string name, DesktopHandle handle)
    {
        Name = name;
        _handle = handle;
    }

    /// <summary>The name local to the interactive window station.</summary>
    public string Name { get; }

    /// <summary>The desktop's fully qualified startup name.</summary>
    public string StartupName => Station + "\\" + Name;

    /// <summary>Creates a new desktop, whose windows remain off the session's input desktop.</summary>
    public static PrivateDesktop Create()
    {
        var name = Prefix + Guid.NewGuid().ToString("N");
        DesktopHandle? handle = null;
        ExceptionDispatchInfo? failure = null;
        // CreateDesktop may associate the calling thread with the result. Never run it on a UI or pool thread.
        var creator = new Thread(() =>
        {
            try
            {
                if (!string.Equals(ObjectName(GetProcessWindowStation()), Station, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("A private study desktop requires the interactive window station.");
                handle = CreateDesktopW(name, null, 0, 0, ReadObjects | CreateWindow, 0);
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the private study desktop.");
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }
        });
        creator.Start();
        creator.Join();
        if (failure is not null)
        {
            handle?.Dispose();
            failure.Throw();
        }
        return new PrivateDesktop(name, handle!);
    }

    /// <summary>Reads the input desktop name so a launch can verify the isolation condition.</summary>
    public static string InputName()
    {
        using var input = OpenInputDesktop(0, false, ReadObjects);
        if (input.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not verify the input desktop.");
        return ObjectName(input.DangerousGetHandle());
    }

#if DEBUG
    /// <summary>Verifies that the current thread and owned frame share a private non-input desktop.</summary>
    public static string RequireOwnedFrame(nint frame, int pid)
    {
        var thread = GetWindowThreadProcessId(frame, out var owner);
        if (thread == 0 || owner != (uint)pid ||
            !string.Equals(ObjectName(GetProcessWindowStation()), Station, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The private study frame has no verified owner on the interactive window station.");
        var name = ObjectName(GetThreadDesktop(thread));
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[Prefix.Length..], "N", out _) ||
            !string.Equals(name, ObjectName(GetThreadDesktop(GetCurrentThreadId())), StringComparison.Ordinal) ||
            string.Equals(name, InputName(), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The worker and CAD frame do not share the same private non-input desktop.");
        return name;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetThreadDesktop(uint thread);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();
#endif

    /// <summary>Reads top-level windows on this desktop without switching to it.</summary>
    public IReadOnlyList<TopWindow> Windows()
    {
        var referenced = false;
        try
        {
            _handle.DangerousAddRef(ref referenced);
            return WindowSnapshot.TopLevel(_handle.DangerousGetHandle());
        }
        finally
        {
            if (referenced)
                _handle.DangerousRelease();
        }
    }

    /// <summary>
    /// Moves the calling thread to this desktop, so the windows it reads through UI Automation or MSAA are found there.
    /// Only a thread that has created no window or hook yet can move (<c>SetThreadDesktop</c>); call it first on a thread
    /// of its own.
    /// </summary>
    public void AttachCurrentThread()
    {
        var referenced = false;
        try
        {
            _handle.DangerousAddRef(ref referenced);
            if (!SetThreadDesktop(_handle.DangerousGetHandle()))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not move the thread to the private study desktop.");
        }
        finally
        {
            if (referenced)
                _handle.DangerousRelease();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _handle.Dispose();

    private static string ObjectName(nint handle)
    {
        var name = new char[256];
        if (!GetUserObjectInformationW(handle, 2, name, name.Length * sizeof(char), out var size))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the Windows object name.");
        return new string(name, 0, size / sizeof(char) - 1);
    }

    private sealed class DesktopHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseDesktop(handle);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetProcessWindowStation();

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern DesktopHandle CreateDesktopW(string name, string? device, nint deviceMode, uint flags, uint access, nint attributes);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(nint desktop);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadDesktop(nint desktop);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern DesktopHandle OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, [Out] char[] output, int bytes, out int needed);
}
