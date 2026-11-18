using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SwAgent.Bridge.Pipes;

/// <summary>
/// The bridge's named pipes (the agent pipe and each worker's private pipe), made with
/// <c>CreateNamedPipeW</c> directly, because .NET can set neither of the first two:
/// <list type="bullet">
/// <item><c>PIPE_REJECT_REMOTE_CLIENTS</c>: no connection from another machine.</item>
/// <item>An explicit DACL: full control for the current user's SID only (not the token's default
/// owner, which is Administrators in an elevated token, as <see cref="PipeOptions.CurrentUserOnly"/>
/// grants); an <c>OWNER RIGHTS</c> entry that leaves the owner only reading the permissions, so being
/// the owner gives no implicit <c>WRITE_DAC</c>; and NETWORK denied.</item>
/// <item>The owner is the token's default owner, which .NET clients opened with
/// <see cref="PipeOptions.CurrentUserOnly"/> (the shim, the worker) check the server against.</item>
/// </list>
/// After a client connects, the server checks who it is: <see cref="ClientUser"/> (the agent pipe)
/// or <see cref="ClientProcessId"/> (a worker pipe, against the process the bridge started).
/// </summary>
internal static partial class SecurePipe
{
    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagFirstPipeInstance = 0x00080000;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint PipeTypeByte = 0x00000000;
    private const uint PipeRejectRemoteClients = 0x00000008;
    private const int ErrorAccessDenied = 5;
    private const int ErrorPipeBusy = 231;

    // Buffers let a writer finish a message while the reader is busy (with 0, a write waits for a read).
    private const uint BufferSize = 64 * 1024;

    /// <summary>The largest number of instances a pipe allows (<c>PIPE_UNLIMITED_INSTANCES</c>).</summary>
    public const int UnlimitedInstances = 255;

    /// <summary>The access rules every bridge pipe gets (see the class remarks).</summary>
    /// <returns>The security.</returns>
    public static PipeSecurity CurrentUserOnly()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The process token names no user.");
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(identity.Owner ?? user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier("S-1-3-4"), PipeAccessRights.ReadPermissions, AccessControlType.Allow)); // OWNER RIGHTS
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    /// <summary>Creates one instance of a server pipe, duplex, byte mode, asynchronous, local clients only.</summary>
    /// <param name="name">The pipe name, without <c>\\.\pipe\</c>.</param>
    /// <param name="maxInstances">How many instances the name allows: 1 for a worker pipe, <see cref="UnlimitedInstances"/> for the agent pipe.</param>
    /// <param name="firstInstance">Fail when the name already exists (another process owns it).</param>
    /// <returns>The pipe, not yet connected.</returns>
    /// <exception cref="IOException">The pipe could not be created (for the first instance: the name is taken).</exception>
    public static NamedPipeServerStream CreateServer(string name, int maxInstances, bool firstInstance)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInstances, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxInstances, UnlimitedInstances);
        var descriptor = CurrentUserOnly().GetSecurityDescriptorBinaryForm();
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        nint handle;
        int error;
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = pinned.AddrOfPinnedObject(),
                InheritHandle = 0,
            };
            handle = CreateNamedPipe(
                @"\\.\pipe\" + name,
                PipeAccessDuplex | FileFlagOverlapped | (firstInstance ? FileFlagFirstPipeInstance : 0),
                PipeTypeByte | PipeRejectRemoteClients,
                (uint)maxInstances,
                BufferSize,
                BufferSize,
                0,
                ref attributes);
            error = Marshal.GetLastPInvokeError();
        }
        finally
        {
            pinned.Free();
        }
        if (handle == -1)
        {
            var reason = error is ErrorAccessDenied or ErrorPipeBusy
                ? $"the pipe {name} is already in use by another process"
                : $"the pipe {name} could not be created";
            throw new IOException($"{Capital(reason)}: {new Win32Exception(error).Message}", error);
        }
        return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, new SafePipeHandle(handle, ownsHandle: true));
    }

    /// <summary>The process id of the connected client.</summary>
    /// <param name="pipe">A connected server pipe.</param>
    /// <returns>The id, or null when Windows cannot tell.</returns>
    public static int? ClientProcessId(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        return GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) ? (int)pid : null;
    }

    /// <summary>
    /// The user SID of the connected client, read by impersonating it (which works for an elevated
    /// client of the same user too). Call it after reading from the pipe.
    /// </summary>
    /// <param name="pipe">A connected server pipe the client has written to.</param>
    /// <returns>The SID, or null when the client cannot be impersonated (an anonymous client).</returns>
    public static SecurityIdentifier? ClientUser(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        // Impersonation is a property of this thread: it is ended in the same synchronous block, and a
        // thread that cannot go back to the bridge's own identity must not run anything else.
        if (!ImpersonateNamedPipeClient(pipe.SafePipeHandle))
            return null;
        try
        {
            using var client = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            return client.User;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            return null; // an anonymous or identification-less client
        }
        finally
        {
            if (!RevertToSelf())
                Environment.FailFast($"SwAgent.Bridge could not stop impersonating a pipe client (RevertToSelf failed with error {Marshal.GetLastPInvokeError()}).");
        }
    }

    /// <summary>Whether the connected client runs as the current user.</summary>
    /// <param name="pipe">A connected server pipe the client has written to.</param>
    /// <returns>True for the same user.</returns>
    public static bool ClientIsCurrentUser(NamedPipeServerStream pipe)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return ClientUser(pipe) is { } client && client == identity.User;
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint SecurityDescriptor;
        public int InheritHandle;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateNamedPipe(string name, uint openMode, uint pipeMode, uint maxInstances, uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes attributes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImpersonateNamedPipeClient(SafePipeHandle pipe);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RevertToSelf();
}
