using System.Runtime.InteropServices;

namespace SwAgent.Bridge;

/// <summary>The Win32 calls of the bridge's start (SPEC/02 §11.3, §11.5).</summary>
internal static partial class BridgeNative
{
    /// <summary>RESTART_NO_PATCH: no restart after an installer update.</summary>
    public const uint RestartNoPatch = 4;

    /// <summary>RESTART_NO_REBOOT: no restart after a reboot for an update.</summary>
    public const uint RestartNoReboot = 8;

    private const int StdInputHandle = -10;

    /// <summary>
    /// Whether the process was started with a standard input (SPEC/02 §11.3): <c>GetStdHandle(STD_INPUT_HANDLE)</c>
    /// is neither 0 nor <c>INVALID_HANDLE_VALUE</c>. A bridge started by the task has none, and in a WinExe
    /// <c>Console.OpenStandardInput()</c> is then <c>Stream.Null</c>, which reads as an immediate end.
    /// </summary>
    /// <returns>True when there is one.</returns>
    public static bool HasStandardInput()
    {
        var handle = GetStdHandle(StdInputHandle);
        return handle != 0 && handle != -1;
    }

    /// <summary>Registers the process with Windows Error Reporting to be restarted after a crash.</summary>
    /// <param name="commandLine">The arguments to restart it with (not the executable).</param>
    /// <param name="flags">RESTART_* flags.</param>
    /// <returns>The HRESULT (0 on success).</returns>
    public static int RegisterRestart(string commandLine, uint flags) => RegisterApplicationRestart(commandLine, flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetStdHandle(int stdHandle);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string commandLine, uint flags);
}
