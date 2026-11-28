using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The shell command reader the shell hooks use (ShellCommand, ShellPrograms).</summary>
public sealed class ShellCommandTests
{
    private static List<ShellSegment> Parse(string command, ShellDialect dialect = ShellDialect.Posix) =>
        [.. Assert.IsAssignableFrom<IReadOnlyList<ShellSegment>>(ShellCommand.Parse(command, dialect))];

    private static ShellDialect Dialect(bool powerShell) => powerShell ? ShellDialect.PowerShell : ShellDialect.Posix;

    private static string[][] Words(string command, ShellDialect dialect = ShellDialect.Posix) =>
        [.. Parse(command, dialect).Select(segment => segment.Words.ToArray())];

    [Fact]
    public void Splits_lists_and_pipelines_and_unquotes_words()
    {
        var segments = Parse("cd '/mnt/c/My Dir' && grep -n \"a|b;c\" x.py | head -5; python run.py || echo failed");
        Assert.Equal(
            [["cd", "/mnt/c/My Dir"], ["grep", "-n", "a|b;c", "x.py"], ["head", "-5"], ["python", "run.py"], ["echo", "failed"]],
            segments.Select(segment => segment.Words.ToArray()));
        Assert.Equal(segments[1].Pipeline, segments[2].Pipeline);
        Assert.Equal(4, segments.Select(segment => segment.Pipeline).Distinct().Count());
    }

    [Fact]
    public void Raw_text_of_each_segment_is_kept()
    {
        const string command = "grep x a.py && python -c 'import win32com'";
        var segments = Parse(command);
        Assert.Equal("grep x a.py", command[segments[0].Start..segments[0].End].Trim());
        Assert.Equal("python -c 'import win32com'", command[segments[1].Start..segments[1].End].Trim());
    }

    [Fact]
    public void Posix_backslashes_escape_and_double_quotes_keep_other_backslashes()
    {
        Assert.Equal([["grep", "-n", "GetActiveObject\\|Dispatch(", "swcom.py"]], Words("grep -n \"GetActiveObject\\|Dispatch(\" swcom.py"));
        Assert.Equal([["echo", "a b"]], Words("echo a\\ b"));
        Assert.Equal([["python", "C:\\work\\edit.py"]], Words("python \"C:\\work\\edit.py\""));
    }

    [Fact]
    public void PowerShell_keeps_backslashes_and_escapes_with_backticks()
    {
        Assert.Equal([["python", "C:\\work\\edit.py"]], Words("python C:\\work\\edit.py", ShellDialect.PowerShell));
        Assert.Equal([["Write-Output", "it's"]], Words("Write-Output 'it''s'", ShellDialect.PowerShell));
        Assert.Equal([["Write-Output", "a b"]], Words("Write-Output a` b", ShellDialect.PowerShell));
        Assert.Equal([["&", "C:\\Python\\python.exe", "x.py"]], Words("& 'C:\\Python\\python.exe' x.py", ShellDialect.PowerShell));
    }

    [Theory]
    [InlineData("echo $(python -c 'import win32com')", false)]
    [InlineData("echo `whoami`", false)]
    [InlineData("diff <(cat a) b", false)]
    [InlineData("( cd x; python y.py )", false)]
    [InlineData("{ python y.py; }", false)]
    [InlineData("python - <<'EOF'\nimport win32com\nEOF", false)]
    [InlineData("Get-ChildItem | ForEach-Object { python $_ }", true)]
    [InlineData("Write-Output (Get-Content x)", true)]
    [InlineData("python -c @'\nimport win32com\n'@", true)]
    public void Substitutions_groups_blocks_and_heredocs_are_compound(string command, bool powerShell)
    {
        Assert.Contains(Parse(command, Dialect(powerShell)), segment => segment.Compound);
    }

    [Fact]
    public void A_heredoc_body_belongs_to_its_segment_and_the_next_line_starts_a_new_one()
    {
        const string command = "cat > x.py <<'EOF'\ndoc.EditSketch()\nEOF\ngrep x y";
        var segments = Parse(command);
        Assert.Equal(2, segments.Count);
        Assert.Contains("doc.EditSketch()", command[segments[0].Start..segments[0].End], StringComparison.Ordinal);
        Assert.Equal(["x.py"], segments[0].RedirectTargets);
        Assert.Equal(["grep", "x", "y"], segments[1].Words);
    }

    [Fact]
    public void Redirections_are_targets_not_words()
    {
        var segment = Assert.Single(Parse("grep -rn x . 2>/dev/null >out.txt 2>&1"));
        Assert.Equal(["grep", "-rn", "x", "."], segment.Words);
        Assert.Equal(["/dev/null", "out.txt"], segment.RedirectTargets);
    }

    [Theory]
    [InlineData("echo 'unterminated", false)]
    [InlineData("echo \"unterminated", false)]
    [InlineData("echo $(unterminated", false)]
    [InlineData("Get-ChildItem | ForEach-Object { x", true)]
    public void Unreadable_commands_give_null(string command, bool powerShell)
    {
        Assert.Null(ShellCommand.Parse(command, Dialect(powerShell)));
    }

    [Theory]
    [InlineData("FOO=1 BAR=2 python x.py", 2)]
    [InlineData("env -i PATH=/bin python x.py", 3)]
    [InlineData("timeout 10 python x.py", 2)]
    [InlineData("nice -n 5 python x.py", 3)]
    [InlineData("uv run --quiet python x.py", 3)]
    [InlineData("if python x.py", 1)]
    [InlineData("X=1", -1)]
    [InlineData("env -S'cat a' ls", 0)]
    [InlineData("env --split-string='cat a' ls", 0)]
    public void The_program_follows_assignments_keywords_and_wrappers(string command, int index)
    {
        Assert.Equal(index, ShellCommand.ProgramIndex(Assert.Single(Parse(command)).Words));
    }

    [Fact]
    public void Long_arguments_are_read_in_linear_time()
    {
        // The hook has a 5 s budget; every shim regex is NonBacktracking, so a long, odd argument stays cheap.
        var spaces = new string(' ', 64 * 1024);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(Parse("sed '1" + spaces + "x' f").TrueForAll(ShellPrograms.IsTextReader));
        Assert.False(Parse("sed '1" + spaces + "e cmd' f").TrueForAll(ShellPrograms.IsTextReader));
        var findings = ShellComWarning.Inspect(new HookShellCall("Bash", "python -c 'x." + spaces + "y" + string.Concat(Enumerable.Repeat(". ", 32 * 1024)) + "'"),
            new ShellHookContext("claude-code"));
        Assert.Empty(findings.WriteCalls);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
    }

    [Theory]
    [InlineData("C:\\Python312\\python.exe", "python")]
    [InlineData("/usr/bin/python3", "python3")]
    [InlineData("Select-String", "select-string")]
    public void Program_names_drop_folders_case_and_exe(string word, string name)
    {
        Assert.Equal(name, ShellCommand.ProgramName(word));
    }

    [Theory]
    [InlineData("grep -n GetActiveObject swcom.py", true)]
    [InlineData("rg -n win32com", true)]
    [InlineData("sed -n '1,40p' swcom.py", true)]
    [InlineData("sed -i 's/a/b/' swcom.py", false)]
    [InlineData("sed -ni 's/a/b/p' swcom.py", false)]
    [InlineData("sed --in-place=.bak 's/a/b/' swcom.py", false)]
    [InlineData("cat swcom.py", true)]
    [InlineData("git -C repo grep -n EditSketch", true)]
    [InlineData("git show HEAD:swcom.py", true)]
    [InlineData("git commit -m 'Fix swModel.EditSketch call'", true)]
    [InlineData("gh pr create --body 'Calls doc.EditSketch'", true)]
    [InlineData("git -c core.pager='python -c x' show", false)]
    [InlineData("grep -n GetActiveObject swcom.py > hits.txt", true)]
    [InlineData("printf 'm.EditSketch()' > /tmp/x.py", false)]
    [InlineData("grep -n model.EditSketch < edit.py", true)]
    [InlineData("git bisect run python edit.py", false)]
    [InlineData("git rebase -x 'python edit.py' main", false)]
    [InlineData("git grep -O'python -c x' GetActiveObject", false)]
    [InlineData("git grep --open=python GetActiveObject", false)]
    [InlineData("git grep -iOpython GetActiveObject", false)]
    [InlineData("git grep -n --heading GetActiveObject", true)]
    [InlineData("git fetch --upload-pack='python x.py' origin", false)]
    [InlineData("python x.py <> job.py", false)]
    [InlineData("sed -n '1,120p' swcom.py", true)]
    [InlineData("sed -n '/GetActiveObject/p' swcom.py", true)]
    [InlineData("sed -n '1e python x.py' swcom.py", false)]
    [InlineData("sed 's/a/b/e' swcom.py", false)]
    [InlineData("sed -n '/x/w out.py' swcom.py", false)]
    [InlineData("rg --pre=python GetActiveObject", false)]
    [InlineData("sort --compress-program=python swcom.py", false)]
    [InlineData("sort -o job.py swcom.py", false)]
    [InlineData("find . -name '*.py'", true)]
    [InlineData("find . -name '*.py' -exec python {} ;", false)]
    [InlineData("python swcom.py", false)]
    [InlineData("echo $(python x.py)", false)]
    [InlineData("xargs python", false)]
    public void Text_readers(string command, bool reader)
    {
        Assert.Equal(reader, Parse(command).TrueForAll(ShellPrograms.IsTextReader));
    }

    [Theory]
    [InlineData("Select-String -Pattern GetActiveObject -Path swcom.py", true)]
    [InlineData("Get-Content swcom.py | Select-String win32com", true)]
    [InlineData("Get-Content swcom.py | Invoke-Expression", false)]
    [InlineData("Get-ChildItem | Where-Object { $_.Name -like '*.py' }", false)]
    public void PowerShell_text_readers(string command, bool reader)
    {
        Assert.Equal(reader, Parse(command, ShellDialect.PowerShell).TrueForAll(ShellPrograms.IsTextReader));
    }

    [Theory]
    [InlineData("ls -la /mnt/c/CAD/*.sldprt", true)]
    [InlineData("test -f a.sldprt && echo found", true)]
    [InlineData("[ -e a.SLDASM ]", true)]
    [InlineData("stat a.sldprt 2>/dev/null", true)]
    [InlineData("find . -iname '*.sldprt'", true)]
    [InlineData("find . -name '*.sldprt' -delete", false)]
    [InlineData("ls > a.sldprt", false)]
    [InlineData("cat a.sldprt", false)]
    [InlineData("cp a.sldprt b.sldprt", false)]
    [InlineData("python -c \"import os; print(os.path.exists('a.sldasm'))\"", false)]
    [InlineData("tree -o a.sldprt .", false)]
    [InlineData("du --files0-from=a.sldprt", false)]
    [InlineData("find . -files0-from a.sldprt", false)]
    [InlineData("git -c core.fsmonitor='cat a.sldprt' status", false)]
    [InlineData("env -S'cat a.sldprt' ls", false)]
    [InlineData("git status --short -- a.sldprt", false)]
    [InlineData("env -u ls cat a.sldprt", false)]
    [InlineData("LS a.sldprt", false)]
    [InlineData("sl a.sldprt", false)]
    [InlineData("ls a.sldprt > $null", false)]
    [InlineData("ls a.sldprt > nul", false)]
    [InlineData("echo junk >&2024-bracket.sldprt", false)]
    [InlineData("echo junk >&0/../gear.sldprt", false)]
    [InlineData("ls a.sldprt 2>&1 >&2", true)]
    [InlineData("exec -a ls cat a.sldprt", false)]
    [InlineData("X=1 ls a.sldprt", false)]
    [InlineData("find.exe /v \"\" a.sldprt", false)]
    [InlineData("/usr/bin/ls a.sldprt", false)]
    [InlineData("[[ -v 'x[$(cat a.sldprt)]' ]]", false)]
    [InlineData("test -v 'x[$(cat a.sldprt)]'", false)]
    [InlineData("printf -v 'x[$(cat a.sldprt)]' 1", false)]
    public void Metadata_readers(string command, bool reader)
    {
        Assert.Equal(reader, Parse(command).TrueForAll(segment => ShellPrograms.IsMetadataReader(segment, ShellDialect.Posix)));
    }

    [Theory]
    [InlineData("find /v \"\" a.sldprt", false)]
    [InlineData("Write-Output ${c:a.sldprt}", false)]
    [InlineData("echo \"${c:a.sldprt}\"", false)]
    [InlineData("stat a.sldprt", false)]
    [InlineData("test -f a.sldprt", false)]
    [InlineData("ls a.sldprt > $null", true)]
    [InlineData("GET-ITEM a.sldprt 2> nul", true)]
    [InlineData("dir a.sldprt \\& Get-Content a.sldprt", false)]
    [InlineData("dir a.sldprt\rGet-Content a.sldprt", false)]
    [InlineData("dir a.sldprt\r\nGet-ChildItem *.sldprt", true)]
    [InlineData("Test-Path C:\\CAD\\a.sldprt", true)]
    [InlineData("Get-ChildItem -Filter *.sldprt | Select-Object FullName", true)]
    public void PowerShell_metadata_readers(string command, bool reader)
    {
        Assert.Equal(reader, Parse(command, ShellDialect.PowerShell).TrueForAll(segment => ShellPrograms.IsMetadataReader(segment, ShellDialect.PowerShell)));
    }

    [Fact]
    public void PowerShell_typographic_quotes_make_a_command_unreadable()
    {
        var curly = "dir 'x" + (char)0x2019 + "; Get-Content gear.sldprt; " + (char)0x2019 + "'";
        Assert.Null(ShellCommand.Parse(curly, ShellDialect.PowerShell));
        Assert.NotNull(ShellCommand.Parse(curly, ShellDialect.Posix));
    }

    [Fact]
    public void An_empty_here_string_is_read()
    {
        var segments = Parse("$x = @'\n'@\nWrite-Output hi", ShellDialect.PowerShell);
        Assert.Equal(2, segments.Count);
        Assert.True(segments[0].Compound);
        Assert.Equal(["Write-Output", "hi"], segments[1].Words);
        Assert.Equal(2, Parse("$x = @\"\r\n\"@\r\nWrite-Output hi", ShellDialect.PowerShell).Count);
    }

    [Theory]
    [InlineData("python edit.py --flag", "edit.py")]
    [InlineData("python3 -u -W ignore edit.py", "edit.py")]
    [InlineData("py -3.12 edit.py", "edit.py")]
    [InlineData("python -m pytest tests", null)]
    [InlineData("python -c 'print(1)'", null)]
    [InlineData("python - < edit.py", null)]
    [InlineData("cscript.exe //nologo //B edit.vbs", "edit.vbs")]
    [InlineData("wscript edit.js", "edit.js")]
    [InlineData("powershell.exe -NoProfile -ExecutionPolicy Bypass -File edit.ps1 -Size 3", "edit.ps1")]
    [InlineData("pwsh edit.ps1", "edit.ps1")]
    [InlineData("powershell -Command Get-Date", null)]
    [InlineData("./edit.py", "./edit.py")]
    [InlineData("grep x edit.py", null)]
    public void Script_files(string command, string? script)
    {
        Assert.Equal(script, ShellPrograms.ScriptFile(Assert.Single(Parse(command))));
    }

    [Theory]
    [InlineData("cd /mnt/c/work", true, "/mnt/c/work")]
    [InlineData("cd", true, null)]
    [InlineData("cd ~/work", true, null)]
    [InlineData("pushd scripts", true, "scripts")]
    [InlineData("popd", true, null)]
    [InlineData("python x.py", false, null)]
    public void Folder_changes(string command, bool changes, string? target)
    {
        Assert.Equal(target, ShellPrograms.FolderChange(Assert.Single(Parse(command)), out var changed));
        Assert.Equal(changes, changed);
    }
}
