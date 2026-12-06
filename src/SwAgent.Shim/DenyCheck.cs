using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwAgent.Shim;

/// <summary>
/// <c>--deny-check</c> (SPEC/01 §10): Claude Code's PreToolUse hook for the file tools on Windows.
/// Reads the hook's JSON on stdin and denies a call whose <c>tool_input</c> names a SolidWorks file
/// (<c>.sldprt</c>, <c>.sldasm</c>, <c>.slddrw</c>), since generic tools must never open those
/// binaries, and a call of a file tool that changes a file (<see cref="WriteTools"/>) on SW-Agent's settings.json, which
/// holds the user's safety mode (SPEC/11 §5.1 item 4). The path fields are those of Claude Code's file tools: <c>file_path</c> (Read, Write,
/// Edit, MultiEdit), <c>notebook_path</c> (NotebookEdit) and <c>path</c> (Grep; a Grep without one
/// searches the working folder and is allowed).
/// </summary>
/// <remarks>
/// It fails closed: when it cannot decide (unreadable or malformed input, a path field that is not
/// a string, a path that cannot be resolved) for a file tool, or for a tool it cannot name, it
/// blocks the call with exit code 2 and the reason on stderr, which Claude Code shows the agent.
/// The input is read as a stream, with no size limit: only the fields above are kept, so a long
/// <c>content</c> costs one token's worth of buffer, never a document.
/// </remarks>
internal static partial class DenyCheck
{
    /// <summary>The hook's answer for a SolidWorks file, printed on stdout with exit code 0.</summary>
    public const string DenyJson =
        """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"SolidWorks files (.sldprt, .sldasm, .slddrw) are opaque binaries, so SW-Agent denies file tools on them. To check that a file exists or to list files, use Glob, or ls / Test-Path in the shell. For its references use sw_references (or Kit.Read.References, whose rows say whether each file Exists); for features, properties or geometry use sw_feature_tree or sw_query with Kit.Read; to change it use the sw_* write tools."}}""";

    /// <summary>
    /// The hook's answer for a file tool that would change SW-Agent's settings.json (SPEC/11 §5.1 item 4), which holds the
    /// user's safety mode. It stops a cooperative agent from changing the mode by accident (DESIGN.md §2).
    /// </summary>
    public const string SettingsDenyJson =
        """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"This is SW-Agent's settings.json, which holds the user's safety mode. Only the user sets the safety mode, from the SW-Agent tray, so SW-Agent denies file tools that change this file. Read the mode in sw_status.safetyMode; if the task needs a different mode, ask the user."}}""";

    /// <summary>Exit code: decided (allowed, or denied with <see cref="DenyJson"/> on stdout).</summary>
    public const int ExitDecided = 0;

    /// <summary>Exit code: could not decide, so the call is blocked (Claude Code's blocking hook error).</summary>
    public const int ExitBlocked = 2;

    /// <summary>Claude Code's tools whose input names a file; the check fails closed for these.</summary>
    public static IReadOnlySet<string> FileTools { get; } = new HashSet<string>(StringComparer.Ordinal) { "Read", "Write", "Edit", "MultiEdit", "NotebookEdit", "Grep" };

    /// <summary>The file tools that change a file; only these are denied on settings.json, which an agent may read.</summary>
    public static IReadOnlySet<string> WriteTools { get; } = new HashSet<string>(StringComparer.Ordinal) { "Write", "Edit", "MultiEdit", "NotebookEdit" };

    /// <summary>The <c>tool_input</c> fields that hold a path.</summary>
    public static IReadOnlyList<string> PathFields { get; } = ["file_path", "notebook_path", "path"];

    private static readonly string[] SolidWorksExtensions = [".sldprt", ".sldasm", ".slddrw"];

    /// <summary>Runs the check.</summary>
    /// <param name="input">The hook input (stdin).</param>
    /// <param name="output">Where a denial goes (stdout).</param>
    /// <param name="log">Where the reason for a block goes (stderr).</param>
    /// <returns><see cref="ExitDecided"/>, or <see cref="ExitBlocked"/> when it cannot decide.</returns>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification =
        "The check must fail closed: an unexpected exception would end the process with an exit code Claude Code treats as a non-blocking error, letting the call through.")]
    public static int Run(Stream input, Stream output, TextWriter log)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            return Decide(input, output, log);
        }
        catch (Exception ex)
        {
            return Block(log, $"the check failed unexpectedly ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static int Decide(Stream input, Stream output, TextWriter log)
    {
        var hook = HookInput.Read(input);
        var failSafe = hook.ToolName is null || FileTools.Contains(hook.ToolName);
        string? undecided = hook.Error;
        if (undecided is null && hook.ToolName is { } tool && FileTools.Contains(tool) && !hook.HasToolInput)
            undecided = $"the {tool} call has no tool_input object";

        if (undecided is null)
        {
            var writes = hook.ToolName is { } name && WriteTools.Contains(name);
            foreach (var path in hook.Paths)
            {
                string? denial;
                try
                {
                    denial = IsSolidWorksFile(path) ? DenyJson : writes && IsSettingsFile(path) ? SettingsDenyJson : null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    undecided = $"cannot resolve the path '{path}': {ex.Message}";
                    break;
                }
                if (denial is not null)
                {
                    output.Write(Encoding.UTF8.GetBytes(denial + "\n"));
                    output.Flush();
                    return ExitDecided;
                }
            }
        }

        if (undecided is null || !failSafe)
            return ExitDecided;
        return Block(log, undecided);
    }

    /// <summary>Writes why the call is blocked to stderr and returns <see cref="ExitBlocked"/>; a failing stderr does not change the outcome.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification =
        "Nothing may turn a block into a crash: the call stays blocked even when stderr cannot be written.")]
    private static int Block(TextWriter log, string reason)
    {
        reason = reason.TrimEnd();
        var sentence = reason.EndsWith('.') ? reason : reason + ".";
        try
        {
            log.WriteLine($"SW-Agent's SolidWorks-file check could not decide, so it blocked this call: {sentence} "
                + "If the path is not a SolidWorks file (.sldprt, .sldasm, .slddrw), retry with a plain absolute path.");
            log.Flush();
        }
        catch (Exception)
        {
            // The exit code alone still blocks the call.
        }
        return ExitBlocked;
    }

    /// <summary>
    /// Whether a path names a SolidWorks file, as Windows would open it. A path other than
    /// <c>\\?\</c> is normalised as Windows does (<see cref="Path.GetFullPath(string)"/>: trailing
    /// periods and spaces, <c>.</c> and <c>..</c>); a stream suffix (<c>::$DATA</c>, <c>:name</c>) is
    /// dropped; a file that exists is also judged by its long name (an 8.3 alias such as
    /// <c>PART~1.SLD</c>) and, for a link, by its final target. POSIX drive paths (<c>/mnt/c/…</c>,
    /// Git Bash's <c>/c/…</c>) are judged as the Windows path too.
    /// </summary>
    /// <param name="path">A path in any form.</param>
    /// <returns>True for <c>.sldprt</c>, <c>.sldasm</c> and <c>.slddrw</c>, in any case.</returns>
    /// <exception cref="ArgumentException">The path cannot be normalised (for example, it holds a NUL).</exception>
    /// <exception cref="IOException">A file that exists cannot be resolved.</exception>
    /// <exception cref="UnauthorizedAccessException">A file that exists cannot be resolved.</exception>
    public static bool IsSolidWorksFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0)
            return false;
        if (path.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("The path holds a NUL character.", nameof(path));

        if (JudgeWindowsPath(path, HasSolidWorksExtension))
            return true;
        return PosixDrivePath(path) is { } windows && JudgeWindowsPath(windows, HasSolidWorksExtension);
    }

    /// <summary>
    /// Whether a path names a data root's settings.json: <c>%LOCALAPPDATA%\SwAgentData\settings.json</c>, a test
    /// instance's <c>SwAgentData-&lt;name&gt;\settings.json</c>, or the same under any user's
    /// <c>C:\Users\&lt;user&gt;\AppData\Local</c> (from WSL, <c>/mnt/c/Users/*/AppData/Local/SwAgentData*/settings.json</c>).
    /// The path is normalised and resolved as <see cref="IsSolidWorksFile"/> does, so an alias or a link to the file counts.
    /// </summary>
    /// <param name="path">A path in any form.</param>
    /// <returns>True for a data root's settings.json, in any case.</returns>
    /// <exception cref="ArgumentException">The path cannot be normalised (for example, it holds a NUL).</exception>
    /// <exception cref="IOException">A file that exists cannot be resolved.</exception>
    /// <exception cref="UnauthorizedAccessException">A file that exists cannot be resolved.</exception>
    public static bool IsSettingsFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0)
            return false;
        if (path.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("The path holds a NUL character.", nameof(path));
        List<string> spellings = [LocalSpelling(path)];
        if (PosixDrivePath(path) is { } windows)
            spellings.Add(LocalSpelling(windows));
        foreach (var spelling in spellings)
        {
            if (JudgeWindowsPath(spelling, IsSettingsPath) || SameFileAsSettings(spelling))
                return true;
        }
        return false;
    }

    /// <summary>
    /// A path as the plain local path Windows opens: <c>\\?\C:\…</c> and <c>\\.\C:\…</c> without the prefix, <c>\\?\UNC\…</c>
    /// as <c>\\…</c>, and an administrative share (<c>\\localhost\C$\…</c>, <c>\\127.0.0.1\c$\…</c>, any host) as the drive it
    /// names, normalised (<see cref="Path.GetFullPath(string)"/>), so no spelling of a data root's settings.json slips past the
    /// name check.
    /// </summary>
    internal static string LocalSpelling(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            path = path[4..];
        path = Path.GetFullPath(path);
        if (AdministrativeShare().Match(path) is { Success: true } share)
            path = Path.GetFullPath(share.Groups["drive"].Value + ":\\" + share.Groups["rest"].Value);
        return path;
    }

    // \\host\X$\rest: the whole drive X through its administrative share.
    [GeneratedRegex(@"^\\\\[^\\]+\\(?<drive>[a-z])\$(?:\\(?<rest>.*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex AdministrativeShare();

    /// <summary>
    /// Whether a local path is, by file identity (volume serial and file id), one of the data roots' settings.json files under
    /// this user's local app data or any user's <c>C:\Users\*\AppData\Local</c>; for a file not yet created, whether its folder
    /// is one of those data roots. This catches what no spelling shows: directory junctions, symbolic links, hard links,
    /// 8.3 names and substituted drives. Remote paths are never opened, and anything that cannot be read counts as no match
    /// (the name check stands).
    /// </summary>
    private static bool SameFileAsSettings(string path)
    {
        try
        {
            var file = WithoutStream(Path.TrimEndingDirectorySeparator(path));
            if (!IsLocalDrivePath(file))
                return false;
            var roots = DataRootIdentities();
            if (roots.Count == 0)
                return false;
            if (FileIdentity(file) is { } identity)
                return roots.Any(root => root.Settings == identity);
            return string.Equals(Path.GetFileName(file), "settings.json", StringComparison.OrdinalIgnoreCase) &&
                Path.GetDirectoryName(file) is { } folder && FileIdentity(folder) is { } folderIdentity &&
                roots.Any(root => root.Folder == folderIdentity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    // The data roots that exist: SwAgentData and SwAgentData-<instance> under each local app data folder, with the identity of
    // the folder and of its settings.json when it exists.
    private static List<(FileId Folder, FileId? Settings)> DataRootIdentities()
    {
        var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } own)
            locals.Add(own);
        foreach (var users in new[] { Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", "Users") })
        {
            if (users is null || !Directory.Exists(users))
                continue;
            foreach (var profile in SafeDirectories(users, "*"))
                locals.Add(Path.Combine(profile, "AppData", "Local"));
        }
        List<(FileId, FileId?)> roots = [];
        foreach (var local in locals)
        {
            foreach (var root in SafeDirectories(local, "SwAgentData*"))
            {
                if (!DataRootName().IsMatch(Path.GetFileName(root)) || FileIdentity(root) is not { } folder)
                    continue;
                roots.Add((folder, FileIdentity(Path.Combine(root, "settings.json"))));
            }
        }
        return roots;
    }

    private static string[] SafeDirectories(string folder, string pattern)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.GetDirectories(folder, pattern) : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return []; // another user's profile, say
        }
    }

    private static bool IsLocalDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
        new DriveInfo(path[..1]).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram;

    private readonly record struct FileId(uint Volume, ulong Index);

    // The volume serial and file index of an existing file or folder, opened for no access with every sharing mode, so a file
    // in use is never disturbed. Null when it does not exist or cannot be opened.
    private static FileId? FileIdentity(string path)
    {
        using var handle = CreateFile(path, 0, 7, 0, 3, 0x02000000, 0); // FILE_SHARE_READ|WRITE|DELETE, OPEN_EXISTING, BACKUP_SEMANTICS
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            return null;
        return new FileId(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out ByHandleFileInformation information);

    // <local app data>\SwAgentData[-<instance>]\settings.json, the local app data folder being this user's or any user's
    // default one (C:\Users\<user>\AppData\Local), as a full Windows path.
    private static bool IsSettingsPath(string full)
    {
        if (!string.Equals(Path.GetFileName(full), "settings.json", StringComparison.OrdinalIgnoreCase) ||
            Path.GetDirectoryName(full) is not { } dataRoot || !DataRootName().IsMatch(Path.GetFileName(dataRoot)) ||
            Path.GetDirectoryName(dataRoot) is not { } local)
            return false;
        var own = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return (own.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(own), local, StringComparison.OrdinalIgnoreCase)) ||
            UserLocalAppData().IsMatch(local);
    }

    // SwAgentData, or a test instance's SwAgentData-<name> (InstanceName: 1-32 letters, digits or '-', not first).
    [GeneratedRegex(@"^SwAgentData(?:-[a-z0-9][a-z0-9-]{0,31})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DataRootName();

    [GeneratedRegex(@"^[a-z]:\\Users\\[^\\]+\\AppData\\Local$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex UserLocalAppData();

    /// <summary><c>/mnt/&lt;d&gt;/…</c> or <c>/&lt;d&gt;/…</c> as <c>&lt;D&gt;:\…</c>; null for any other path.</summary>
    internal static string? PosixDrivePath(string path)
    {
        if (!path.StartsWith('/'))
            return null;
        var rest = path.StartsWith("/mnt/", StringComparison.Ordinal) ? path[5..] : path[1..];
        if (rest.Length == 0 || !char.IsAsciiLetter(rest[0]) || (rest.Length > 1 && rest[1] != '/'))
            return null;
        return char.ToUpperInvariant(rest[0]) + ":\\" + rest[Math.Min(2, rest.Length)..].Replace('/', '\\');
    }

    private static bool JudgeWindowsPath(string path, Func<string, bool> protectedPath)
    {
        var verbatim = path.StartsWith(@"\\?\", StringComparison.Ordinal);
        // A trailing separator (a.sldprt\) still names the file, so it is judged without one.
        var full = Path.TrimEndingDirectorySeparator(verbatim ? path : Path.GetFullPath(path));
        var file = WithoutStream(full);
        if (protectedPath(file))
            return true;

        var info = new FileInfo(file);
        if (info.LinkTarget is not null)
        {
            var target = File.ResolveLinkTarget(file, returnFinalTarget: true);
            if (target is not null && protectedPath(target.FullName))
                return true;
        }
        if (info.Exists && protectedPath(LongPath(file)))
            return true;
        return false;
    }

    /// <summary>The path without a stream suffix on its last name (<c>a.sldprt::$DATA</c>, <c>a.sldprt:s</c>, <c>a.sldprt:s:$DATA</c>).</summary>
    private static string WithoutStream(string path)
    {
        var nameStart = path.AsSpan().LastIndexOfAny('\\', '/') + 1;
        // A drive's colon ("C:") is not a stream separator; it only appears in a path with no separator after it.
        var colon = path.IndexOf(':', nameStart);
        if (colon == 1 && nameStart == 0)
            colon = path.IndexOf(':', 2);
        return colon < 0 ? path : path[..colon];
    }

    private static bool HasSolidWorksExtension(string path)
    {
        foreach (var extension in SolidWorksExtensions)
        {
            if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>The long form of an existing file's path (8.3 aliases expanded).</summary>
    private static string LongPath(string path)
    {
        var buffer = new char[Math.Max(path.Length + 1, 260)];
        while (true)
        {
            var length = GetLongPathName(path, buffer, (uint)buffer.Length);
            if (length == 0)
                throw new IOException($"GetLongPathName failed (Win32 error {Marshal.GetLastPInvokeError()}).");
            if (length < buffer.Length)
                return new string(buffer, 0, (int)length);
            buffer = new char[length];
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetLongPathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetLongPathName(string shortPath, [Out] char[] longPath, uint bufferLength);
}

/// <summary>
/// The parts of a PreToolUse hook input the deny check needs, read as a stream with
/// <see cref="Utf8JsonReader"/>: <c>tool_name</c> and the <see cref="DenyCheck.PathFields"/> of
/// <c>tool_input</c>. Nothing else is kept, and there is no size limit.
/// </summary>
internal sealed class HookInput
{
    private HookInput()
    {
    }

    /// <summary>The <c>tool_name</c>, when read before any error.</summary>
    public string? ToolName { get; private set; }

    /// <summary>Whether <c>tool_input</c> is an object.</summary>
    public bool HasToolInput { get; private set; }

    /// <summary>The string values of the path fields, in input order.</summary>
    public List<string> Paths { get; } = [];

    /// <summary>Why the input could not be read in full; null when it was.</summary>
    public string? Error { get; private set; }

    /// <summary>Reads a hook input to its end.</summary>
    /// <param name="input">The stream.</param>
    /// <returns>What was read; <see cref="Error"/> says when the input was not a complete, valid hook input.</returns>
    public static HookInput Read(Stream input)
    {
        var hook = new HookInput();
        try
        {
            hook.Scan(input);
        }
        catch (JsonException ex)
        {
            hook.Error = "the hook input is not a valid hook input: " + ex.Message;
        }
        catch (IOException ex)
        {
            hook.Error = "the hook input could not be read: " + ex.Message;
        }
        catch (InvalidOperationException ex)
        {
            // GetString on a string that does not decode, such as a lone surrogate escape.
            hook.Error = "the hook input holds text that cannot be decoded: " + ex.Message;
        }
        return hook;
    }

    private void Scan(Stream input)
    {
        var buffer = new byte[64 * 1024];
        var length = 0;
        var final = false;
        var state = new JsonReaderState(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
        var scanner = new Scanner(this);
        while (true)
        {
            // Fill the buffer before each parse, and double it when a token does not fit, so a long
            // token arriving in small reads is rescanned O(log n) times, not once per read.
            if (length == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);
            while (!final && length < buffer.Length)
            {
                var read = input.Read(buffer, length, buffer.Length - length);
                if (read == 0)
                    final = true;
                length += read;
            }

            var reader = new Utf8JsonReader(buffer.AsSpan(0, length), final, state);
            while (reader.Read())
                scanner.Token(ref reader);
            if (final)
            {
                // A final block that reads to its end without throwing holds one complete value.
                return;
            }
            var consumed = (int)reader.BytesConsumed;
            state = reader.CurrentState;
            buffer.AsSpan(consumed, length - consumed).CopyTo(buffer);
            length -= consumed;
        }
    }

    /// <summary>Follows the tokens: the root object, its <c>tool_name</c>, and the path fields of its <c>tool_input</c>.</summary>
    private sealed class Scanner(HookInput hook)
    {
        private string? _rootProperty;
        private string? _toolInputProperty;
        private bool _inToolInput;

        public void Token(ref Utf8JsonReader reader)
        {
            var depth = reader.CurrentDepth;
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName when depth == 1:
                    _rootProperty = reader.GetString();
                    return;
                case JsonTokenType.PropertyName when depth == 2 && _inToolInput:
                    _toolInputProperty = reader.GetString();
                    return;
                case JsonTokenType.EndObject when depth == 1:
                    _inToolInput = false;
                    return;
                case JsonTokenType.PropertyName or JsonTokenType.Comment:
                    return;
                case JsonTokenType.EndObject or JsonTokenType.EndArray:
                    return;
            }

            // A value (or the start of one).
            if (depth == 0)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                    throw new JsonException("The hook input is not a JSON object.");
            }
            else if (depth == 1 && _rootProperty == "tool_name")
            {
                hook.ToolName = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }
            else if (depth == 1 && _rootProperty == "tool_input")
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                    throw new JsonException("tool_input is not an object.");
                hook.HasToolInput = true;
                _inToolInput = true;
            }
            else if (depth == 2 && _inToolInput && _toolInputProperty is { } field && DenyCheck.PathFields.Contains(field))
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.String:
                        hook.Paths.Add(reader.GetString()!);
                        break;
                    case JsonTokenType.Null:
                        break;
                    default:
                        throw new JsonException($"tool_input.{field} is not a string.");
                }
            }
        }
    }
}
