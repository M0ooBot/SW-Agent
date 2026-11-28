using System.Buffers;
using System.Text.RegularExpressions;

namespace SwAgent.Shim;

/// <summary>
/// What the hooks need to know about the programs in a shell segment (<see cref="ShellCommand"/>):
/// whether it only reads text, whether it only reads file metadata, where it changes folder, and
/// which script file it runs.
/// </summary>
internal static partial class ShellPrograms
{
    // Programs that read or print text and run no code from their arguments. A segment of these is
    // search or display, so COM names in its arguments (grep -n GetActiveObject swcom.py) are not automation.
    // git and gh are here because their arguments are text (a commit message, a pull request body);
    // the git subcommands that run commands of their own are not (GitTextSubcommands).
    private static readonly HashSet<string> TextReaders = new(StringComparer.Ordinal)
    {
        // POSIX tools.
        "grep", "egrep", "fgrep", "rg", "ag", "ack", "sed", "cat", "bat", "batcat", "head", "tail", "less", "more",
        "wc", "nl", "od", "xxd", "hexdump", "strings", "sort", "uniq", "cut", "tr", "column", "diff", "cmp", "comm",
        "file", "ls", "dir", "stat", "find", "tree", "du", "realpath", "readlink", "basename", "dirname", "pwd",
        "echo", "printf", "true", "false", "test", "[", "[[", "jq", "cd", "chdir", "pushd", "popd", "type", "which",
        "where", "findstr", "git", "gh",

        // PowerShell cmdlets and their aliases.
        "select-string", "sls", "get-content", "gc", "get-childitem", "gci", "get-item", "gi", "test-path",
        "resolve-path", "split-path", "join-path", "measure-object", "measure", "select-object", "select",
        "sort-object", "format-table", "ft", "format-list", "fl", "out-string", "out-host", "write-output",
        "write-host", "get-location", "gl", "set-location", "sl", "push-location", "pop-location",
    };

    // Programs that read file metadata (names, sizes, times) or print their arguments, never file content.
    // The Codex guard lets these name a SolidWorks file: an existence check or a listing is not opening the binary.
    // One list per shell, as each resolves the name: POSIX commands are case-sensitive; PowerShell cmdlets and
    // aliases are not, and a name PowerShell would look up on PATH (stat, test) is not in its list.
    private static readonly HashSet<string> PosixMetadataReaders = new(StringComparer.Ordinal)
    {
        "ls", "dir", "stat", "test", "[", "find", "realpath", "readlink", "basename", "dirname",
        "pwd", "cd", "pushd", "popd", "echo", "true", "false",
    };

    private static readonly HashSet<string> PowerShellMetadataReaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Test-Path", "Get-Item", "gi", "Get-ChildItem", "gci", "ls", "dir", "Resolve-Path", "rvpa", "Split-Path",
        "Select-Object", "select", "Format-Table", "ft", "Format-List", "fl", "Measure-Object", "measure", "Sort-Object",
        "Get-Location", "gl", "pwd", "Set-Location", "sl", "cd", "chdir", "Push-Location", "pushd", "Pop-Location", "popd",
        "Write-Output", "echo", "write", "Write-Host",
    };

    // find primaries that run a program, write a file or delete.
    private static readonly HashSet<string> FindActions = new(StringComparer.Ordinal)
    {
        "-exec", "-execdir", "-ok", "-okdir", "-delete", "-fprint", "-fprint0", "-fprintf", "-fls", "-files0-from",
    };

    // git subcommands that take no command to run from their arguments (unlike bisect run, rebase -x,
    // submodule foreach, or the --upload-pack and --exec options of the remote ones).
    private static readonly HashSet<string> GitTextSubcommands = new(StringComparer.Ordinal)
    {
        "grep", "show", "log", "diff", "blame", "annotate", "status", "ls-files", "ls-tree", "cat-file", "rev-parse",
        "describe", "shortlog", "whatchanged", "commit", "tag", "add", "rm", "mv", "restore", "checkout", "switch",
        "branch", "stash", "reset", "notes",
    };

    private static readonly HashSet<string> FolderChangers = new(StringComparer.Ordinal)
    {
        "cd", "chdir", "pushd", "set-location", "sl", "push-location", "popd", "pop-location",
    };

    // Changes to a folder the hook cannot know (the top of the folder stack).
    private static readonly HashSet<string> FolderPoppers = new(StringComparer.Ordinal) { "popd", "pop-location" };

    private static readonly SearchValues<char> VersionCharacters = SearchValues.Create("0123456789.");

    // Extensions of scripts a shell or Windows runs directly (./edit.py, .\edit.ps1, edit.vbs).
    private static readonly string[] DirectScriptExtensions = [".py", ".pyw", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf"];

    /// <summary>
    /// Whether a segment only reads or prints text (and so runs no automation). Writing a script file
    /// (printf … &gt; edit.py) is not reading: the script may run next, before the hook can read it.
    /// </summary>
    public static bool IsTextReader(ShellSegment segment) =>
        !segment.OutputTargets.Exists(IsScriptFile) && Is(segment, TextReaders);

    /// <summary>
    /// Whether a segment only reads file metadata. It is deliberately narrow, because it lets a command
    /// name a SolidWorks file: the program is the segment's first word, a bare name (no folder, no
    /// <c>.exe</c>, so WSL never runs a Windows program of that name) in the list of the shell that
    /// runs it, no word holds an expansion (<c>$</c>, a backtick), and nothing is redirected but to
    /// that shell's null device (<c>/dev/null</c>; <c>$null</c> or <c>NUL</c> in PowerShell).
    /// </summary>
    /// <param name="segment">The segment.</param>
    /// <param name="shell">The shell that runs it, which decides what its program name means.</param>
    public static bool IsMetadataReader(ShellSegment segment, ShellDialect shell)
    {
        var words = segment.Words;
        var posix = shell == ShellDialect.Posix;
        if (segment.Compound || words.Count == 0 ||
            !segment.RedirectTargets.TrueForAll(target => posix ? target == "/dev/null" : target.Equals("$null", StringComparison.OrdinalIgnoreCase) || target.Equals("nul", StringComparison.OrdinalIgnoreCase)))
            return false;
        var program = words[0];
        if (program.AsSpan().IndexOfAny('/', '\\') >= 0 || program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            words.Exists(word => word.AsSpan().IndexOfAny('$', Backtick) >= 0))
            return false;
        if (!(posix ? PosixMetadataReaders : PowerShellMetadataReaders).Contains(program))
            return false;
        return program != "find" || !words.Exists(FindActions.Contains);
    }

    private const char Backtick = '`';

    private static bool IsScriptFile(string path) =>
        DirectScriptExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));


    /// <summary>The folder a segment changes to (<c>cd</c>, <c>Set-Location</c>, <c>pushd</c>), or null.</summary>
    /// <param name="segment">The segment.</param>
    /// <param name="changes">Whether the segment changes folder at all (a <c>cd</c> to an unknown place gives true and null).</param>
    public static string? FolderChange(ShellSegment segment, out bool changes)
    {
        var words = segment.Words;
        var i = ShellCommand.ProgramIndex(words);
        changes = i >= 0 && FolderChangers.Contains(ShellCommand.ProgramName(words[i]));
        if (!changes || segment.Compound || FolderPoppers.Contains(ShellCommand.ProgramName(words[i])))
            return null;
        var target = words.Skip(i + 1).LastOrDefault(word => !word.StartsWith('-'));
        return target is null or "~" || target.StartsWith("~/", StringComparison.Ordinal) ? null : target;
    }

    /// <summary>
    /// The script file a segment runs: <c>python</c>/<c>py</c> with a script, <c>cscript</c>/<c>wscript</c>,
    /// <c>powershell</c>/<c>pwsh -File</c>, or a script named as the program; null for anything else.
    /// </summary>
    public static string? ScriptFile(ShellSegment segment)
    {
        var words = segment.Words;
        var i = ShellCommand.ProgramIndex(words);
        if (i < 0)
            return null;
        var name = ShellCommand.ProgramName(words[i]);
        var args = words.Skip(i + 1).ToList();
        if (IsPython(name))
            return PythonScript(args);
        if (name is "cscript" or "wscript")
            return args.FirstOrDefault(arg => !arg.StartsWith("//", StringComparison.Ordinal));
        if (name is "powershell" or "pwsh")
            return PowerShellScript(args);
        return DirectScriptExtensions.Any(extension => name.EndsWith(extension, StringComparison.Ordinal)) ? words[i] : null;
    }

    private static bool Is(ShellSegment segment, HashSet<string> programs)
    {
        if (segment.Compound)
            return false;
        var words = segment.Words;
        var i = ShellCommand.ProgramIndex(words);
        if (i < 0)
            return true;
        var name = ShellCommand.ProgramName(words[i]);
        if (!programs.Contains(name))
            return false;
        var args = words.Skip(i + 1).ToList();
        return name switch
        {
            "sed" => !args.Exists(IsSedInPlace) && !args.Exists(arg => SedRuns().IsMatch(arg)),
            // rg --pre runs a preprocessor on each file; sort --compress-program runs a compressor; -o writes a file.
            "rg" => !args.Exists(arg => arg.StartsWith("--pre", StringComparison.Ordinal)),
            "sort" => !args.Exists(arg => arg.StartsWith("--compress-program", StringComparison.Ordinal) ||
                arg.StartsWith("--output", StringComparison.Ordinal) || arg.StartsWith("-o", StringComparison.Ordinal)),
            "tree" => !args.Exists(arg => arg.StartsWith("-o", StringComparison.Ordinal)),
            "find" => !args.Exists(FindActions.Contains),
            "git" => GitSubcommand(args) is { } subcommand && GitTextSubcommands.Contains(subcommand) &&
                !(subcommand == "grep" && args.Exists(IsGitGrepPager)),
            _ => true,
        };
    }

    // GNU sed's e and w commands and the e and w flags of s/// run a command or write a file:
    // "1e cmd", "/x/w out.py", "s/a/b/e". A heuristic over the script text, so any such letter at a command
    // position counts. NonBacktracking keeps it linear on any argument (nested \s* would backtrack).
    [GeneratedRegex(@"(?:^|[;{}\n])\s*(?:(?:\d+|\$|/(?:[^/\\]|\\.)*/)\s*(?:,\s*(?:\d+|\$|/(?:[^/\\]|\\.)*/|[+~]\d+))?\s*!?\s*)?[ewW](?:\s|$)|s/(?:[^/\\]|\\.)*/(?:[^/\\]|\\.)*/[a-zA-Z0-9]*[ew]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SedRuns();

    // -i, -i.bak, -ni, --in-place[=suffix]: sed editing files in place.
    private static bool IsSedInPlace(string arg) =>
        arg.StartsWith("--in-place", StringComparison.Ordinal) ||
        (arg.Length > 1 && arg[0] == '-' && arg[1] != '-' && arg.AsSpan(1).TrimStart("nEsrzub").StartsWith("i"));

    // git grep -O / --open-files-in-pager runs a command on the matching files. git takes abbreviated long
    // options (--open) and bundled short ones (-iOcmd), so any such spelling counts.
    private static bool IsGitGrepPager(string arg) =>
        (arg.Length > 3 && arg.StartsWith("--o", StringComparison.Ordinal) && "--open-files-in-pager".StartsWith(arg.Split('=')[0], StringComparison.Ordinal)) ||
        (arg.Length > 1 && arg[0] == '-' && arg[1] != '-' && arg.Contains('O', StringComparison.Ordinal));

    // The git subcommand after global options (-C <path>, --no-pager, --git-dir=…); null when there is
    // none, or when the options set configuration (-c core.pager=…, --config-env, --exec-path), which can run any command.
    private static string? GitSubcommand(List<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("-c", StringComparison.Ordinal) || arg.StartsWith("--config-env", StringComparison.Ordinal) ||
                arg.StartsWith("--exec-path", StringComparison.Ordinal))
                return null;
            if (arg is "-C" or "--git-dir" or "--work-tree" or "--namespace")
                i++;
            else if (!arg.StartsWith('-'))
                return arg;
        }
        return null;
    }

    private static bool IsPython(string name)
    {
        if (name is "py" or "pyw" or "pythonw")
            return true;
        if (!name.StartsWith("python", StringComparison.Ordinal))
            return false;
        return name.AsSpan(6).IndexOfAnyExcept(VersionCharacters) < 0;
    }

    // python [options] script [args]: -c and -m run no file, '-' reads stdin; -W and -X take a value.
    private static string? PythonScript(List<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg is "-c" or "-m" or "-")
                return null;
            if (arg is "-W" or "-X" or "--check-hash-based-pycs")
            {
                i++;
                continue;
            }
            if (!arg.StartsWith('-'))
                return arg;
        }
        return null;
    }

    // powershell -File script, or a first positional .ps1; -Command and -EncodedCommand run no file.
    private static string? PowerShellScript(List<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i].ToLowerInvariant();
            if (arg is "-file" or "-f" or "/file")
                return i + 1 < args.Count ? args[i + 1] : null;
            if (arg is "-command" or "-c" or "-encodedcommand" or "-enc" or "-e" or "-ec")
                return null;
            if (arg is "-executionpolicy" or "-ep" or "-ex" or "-windowstyle" or "-w" or "-outputformat" or "-of" or
                "-inputformat" or "-if" or "-version" or "-v" or "-configurationname" or "-config" or "-workingdirectory" or
                "-wd" or "-settingsfile" or "-psconsolefile")
            {
                i++;
                continue;
            }
            if (!arg.StartsWith('-'))
                return arg.EndsWith(".ps1", StringComparison.Ordinal) ? args[i] : null;
        }
        return null;
    }
}
