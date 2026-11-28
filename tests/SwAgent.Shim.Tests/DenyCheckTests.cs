using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>The PreToolUse deny check (SPEC/01 §10, §14 item 11).</summary>
public sealed partial class DenyCheckTests
{
    private static (int Exit, string Output, string Log) Run(Stream input)
    {
        using var output = new MemoryStream();
        using var log = new StringWriter();
        var exit = DenyCheck.Run(input, output, log);
        return (exit, Encoding.UTF8.GetString(output.ToArray()), log.ToString());
    }

    private static (int Exit, string Output, string Log) Run(string input) => Run(new MemoryStream(Encoding.UTF8.GetBytes(input)));

    private static string HookJson(string tool, params (string Name, string Value)[] fields)
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("session_id", "s");
            w.WriteString("hook_event_name", "PreToolUse");
            w.WriteString("tool_name", tool);
            w.WriteStartObject("tool_input");
            foreach (var (name, value) in fields)
                w.WriteString(name, value);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void AssertDenied((int Exit, string Output, string Log) run)
    {
        Assert.Equal(DenyCheck.ExitDecided, run.Exit);
        Assert.Equal(DenyCheck.DenyJson + "\n", run.Output);
    }

    private static void AssertAllowed((int Exit, string Output, string Log) run)
    {
        Assert.Equal(DenyCheck.ExitDecided, run.Exit);
        Assert.Equal("", run.Output);
    }

    private static void AssertBlocked((int Exit, string Output, string Log) run)
    {
        Assert.Equal(DenyCheck.ExitBlocked, run.Exit);
        Assert.Equal("", run.Output);
        Assert.Contains("could not decide", run.Log, StringComparison.Ordinal);
    }

    // ---- Paths ----

    [Theory]
    [InlineData(@"C:\work\part.sldprt")]
    [InlineData(@"C:\work\PART.SLDPRT")]
    [InlineData(@"C:/work/Asm.SldAsm")]
    [InlineData("drawing.slddrw")]
    [InlineData(@"C:\work\part.sldprt.")]
    [InlineData(@"C:\work\part.sldprt . .")]
    [InlineData(@"C:\work\part.sldprt\.")]
    [InlineData(@"C:\work\part.sldprt\foo\..")]
    [InlineData(@"C:\work\x\..\.\part.sldprt")]
    [InlineData(@"C:\work\part.sldprt::$DATA")]
    [InlineData(@"C:\work\part.SLDPRT::$data.")]
    [InlineData(@"C:\work\part.sldprt:Zone.Identifier")]
    [InlineData(@"C:part.sldprt")]
    [InlineData(@"\\server\share\part.sldprt")]
    [InlineData(@"\\?\C:\work\part.sldprt")]
    [InlineData(@"\\.\C:\work\x\..\part.sldprt")]
    [InlineData("/mnt/c/work/asm.SLDASM")]
    [InlineData("/mnt/d/work/part.sldprt.")]
    [InlineData("/mnt/c/work/part.sldprt/x/..")]
    [InlineData("/c/work/drawing.slddrw")]
    [InlineData(@"C:\work\a.sldprt\")]
    [InlineData("C:/work/a.SLDASM/")]
    [InlineData("a.slddrw\\")]
    [InlineData("/mnt/c/work/a.sldprt/")]
    public void SolidWorks_files_are_recognised_as_windows_opens_them(string path) =>
        Assert.True(DenyCheck.IsSolidWorksFile(path));

    [Theory]
    [InlineData("part.sldprt.bak")]
    [InlineData("part.sldprtx")]
    [InlineData(@"C:\work\notes.md")]
    [InlineData(@"C:\work\part.sldprt\notes.md")]
    [InlineData("sldprt")]
    [InlineData("")]
    [InlineData("a.sldlfp")]
    [InlineData("/home/u/notes.md")]
    [InlineData(@"\\?\C:\work\part.sldprt.")]
    public void Other_files_are_not(string path) => Assert.False(DenyCheck.IsSolidWorksFile(path));

    [Theory]
    [InlineData("/mnt/c/work/x.txt", @"C:\work\x.txt")]
    [InlineData("/mnt/d", @"D:\")]
    [InlineData("/c/Users/u", @"C:\Users\u")]
    [InlineData("/mnt/cd/x", null)]
    [InlineData("/home/u/x", null)]
    [InlineData(@"C:\x", null)]
    public void Posix_drive_paths_map_to_windows_paths(string path, string? windows) =>
        Assert.Equal(windows, DenyCheck.PosixDrivePath(path));

    [Fact]
    public void A_path_with_a_nul_cannot_be_judged() =>
        Assert.Throws<ArgumentException>(() => DenyCheck.IsSolidWorksFile("C:\\x\0.txt"));

    [Fact]
    public void An_8_3_alias_of_an_existing_file_is_judged_by_its_long_name()
    {
        using var folder = new TempFolder();
        var part = Path.Combine(folder.Path, "longer name part.sldprt");
        File.WriteAllBytes(part, []);
        var shortPath = ShortPath(part);
        Assert.SkipWhen(string.Equals(shortPath, part, StringComparison.OrdinalIgnoreCase), "8.3 names are off on the temp folder's volume.");
        Assert.False(shortPath.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase), shortPath);

        Assert.True(DenyCheck.IsSolidWorksFile(shortPath));
        var notes = Path.Combine(folder.Path, "longer name notes.txt");
        File.WriteAllBytes(notes, []);
        Assert.False(DenyCheck.IsSolidWorksFile(ShortPath(notes)));
    }

    [Fact]
    public void A_link_is_judged_by_its_final_target_existing_or_not()
    {
        using var folder = new TempFolder();
        var part = Path.Combine(folder.Path, "part.sldprt");
        File.WriteAllBytes(part, []);
        var link = Path.Combine(folder.Path, "harmless.txt");
        try
        {
            File.CreateSymbolicLink(link, part);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Creating symbolic links needs Developer Mode or elevation here: " + ex.Message);
        }
        var chained = Path.Combine(folder.Path, "chained.txt");
        File.CreateSymbolicLink(chained, link);
        var dangling = Path.Combine(folder.Path, "dangling.txt");
        File.CreateSymbolicLink(dangling, Path.Combine(folder.Path, "not yet.SLDASM"));

        Assert.True(DenyCheck.IsSolidWorksFile(link));
        Assert.True(DenyCheck.IsSolidWorksFile(chained));
        Assert.True(DenyCheck.IsSolidWorksFile(dangling));

        var text = Path.Combine(folder.Path, "notes.txt");
        File.WriteAllBytes(text, []);
        var textLink = Path.Combine(folder.Path, "notes-link.md");
        File.CreateSymbolicLink(textLink, text);
        Assert.False(DenyCheck.IsSolidWorksFile(textLink));
    }

    // ---- Hook input ----

    [Theory]
    [InlineData("Read", "file_path", "/mnt/c/w/part.sldprt")]
    [InlineData("Edit", "file_path", @"C:\w\PART.SLDPRT")]
    [InlineData("Write", "file_path", @"C:\w\x.slddrw\.")]
    [InlineData("MultiEdit", "file_path", "asm.sldasm")]
    [InlineData("NotebookEdit", "notebook_path", "book.sldprt")]
    [InlineData("Grep", "path", "a.sldprt")]
    public void A_solidworks_path_in_any_path_field_is_denied(string tool, string field, string path) =>
        AssertDenied(Run(HookJson(tool, (field, path))));

    [Fact]
    public void Any_one_solidworks_path_is_enough() =>
        AssertDenied(Run(HookJson("Read", ("file_path", "a.txt"), ("path", "b.SLDASM"))));

    [Theory]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":"/home/u/notes.md"}}""")]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":null}}""")]
    [InlineData("""{"tool_name":"Write","tool_input":{"file_path":"a.txt","content":"part.sldprt","nested":{"file_path":"x.sldprt"}}}""")]
    [InlineData("""{"tool_name":"Bash","tool_input":{"command":"cat part.sldprt"}}""")]
    [InlineData("""{"tool_name":"Bash"}""")]
    [InlineData("""{"tool_name":"Bash","tool_input":"x"}""")]
    [InlineData("""{"tool_name":"Bash","tool_input":{"path":"C:\u0000x"}}""")]
    [InlineData("""{"tool_name":"Grep","tool_input":{"pattern":"sldprt","glob":"*.sldprt"}}""")]
    [InlineData("""{"tool_name":"Grep","tool_input":{"pattern":"x","path":"C:\\work"}}""")]
    public void Anything_else_is_allowed_silently(string input) => AssertAllowed(Run(input));

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":"part.txt",""")]
    [InlineData("[]")]
    [InlineData("\"Read\"")]
    [InlineData("""{"tool_name":"Read","tool_input":{}}{}""")]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":42}}""")]
    [InlineData("""{"tool_name":"Edit","tool_input":{"file_path":["part.sldprt"]}}""")]
    [InlineData("""{"tool_name":"Read","tool_input":"part.sldprt"}""")]
    [InlineData("""{"tool_name":"Read"}""")]
    [InlineData("""{"tool_input":{"file_path":7}}""")]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":"C:\u0000x.txt"}}""")]
    [InlineData("""{"tool_name":"Grep","tool_input":{"pattern":"x","path":7}}""")]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":"\ud800.sldprt"}}""")]
    [InlineData("""{"\ud800":1,"tool_name":"Read","tool_input":{"file_path":"a.txt"}}""")]
    [InlineData("""{"tool_name":"Read","tool_input":{"\ud800":1,"file_path":"a.txt"}}""")]
    [InlineData("""{"tool_name":"Re\ud800ad","tool_input":{"file_path":"a.txt"}}""")]
    public void When_it_cannot_decide_for_a_file_tool_it_blocks(string input) => AssertBlocked(Run(input));

    [Fact]
    public void A_stdin_that_breaks_blocks() => AssertBlocked(Run(new BrokenStream()));

    [Fact]
    public void Any_unexpected_failure_blocks()
    {
        AssertBlocked(Run(new FailingStream(new InvalidOperationException("unexpected"))));
        AssertBlocked(Run(new FailingStream(new NotSupportedException("unexpected"))));

        // A denial that cannot be written blocks too.
        using var log = new StringWriter();
        var exit = DenyCheck.Run(new MemoryStream(Encoding.UTF8.GetBytes(HookJson("Read", ("file_path", "a.sldprt")))), new FailingStream(new IOException("stdout closed")), log);
        Assert.Equal(DenyCheck.ExitBlocked, exit);
        Assert.Contains("stdout closed", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_block_whose_stderr_fails_is_still_a_block()
    {
        using var output = new MemoryStream();
        Assert.Equal(DenyCheck.ExitBlocked, DenyCheck.Run(new MemoryStream("not json"u8.ToArray()), output, new FailingWriter()));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"tool_name":"Read","tool_input":{"file_path":"C:\u0000x.txt"}}""")]
    [InlineData("""{"tool_name":"Read"}""")]
    public void The_reason_reads_as_one_sentence_each(string input)
    {
        var (_, _, log) = Run(input);
        Assert.DoesNotContain("..", log, StringComparison.Ordinal);
        Assert.Contains(". If the path is not a SolidWorks file", log, StringComparison.Ordinal);
    }

    [Fact]
    public void Input_of_any_size_is_read_and_only_the_path_fields_matter()
    {
        var content = new string('x', 6 * 1024 * 1024);
        AssertDenied(Run(HookJson("Write", ("content", content), ("file_path", @"C:\w\part.sldprt"))));
        AssertAllowed(Run(HookJson("Write", ("content", content), ("file_path", @"C:\w\notes.md"))));
    }

    [Fact]
    public void Input_arriving_a_few_bytes_at_a_time_is_read_whole()
    {
        var json = Encoding.UTF8.GetBytes(HookJson("Edit", ("old_string", new string('é', 100_000)), ("new_string", "b"), ("file_path", "x.sldprt")));
        AssertDenied(Run(new TrickleStream(json)));
    }

    [Fact]
    public void The_deny_answer_is_the_hook_shape_claude_code_reads()
    {
        using var document = JsonDocument.Parse(DenyCheck.DenyJson);
        var output = document.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", output.GetProperty("hookEventName").GetString());
        Assert.Equal("deny", output.GetProperty("permissionDecision").GetString());
        var reason = output.GetProperty("permissionDecisionReason").GetString()!;
        // The reason points to what to use instead: existence checks, references, contents.
        Assert.Contains("Glob", reason, StringComparison.Ordinal);
        Assert.Contains("sw_references", reason, StringComparison.Ordinal);
        Assert.Contains("Kit.Read.References", reason, StringComparison.Ordinal);
        Assert.Contains("Exists", reason, StringComparison.Ordinal);
    }

    private static string ShortPath(string path)
    {
        var buffer = new char[1024];
        var length = GetShortPathName(path, buffer, (uint)buffer.Length);
        Assert.True(length is > 0 and < 1024, "GetShortPathName failed: " + Marshal.GetLastPInvokeError());
        return new string(buffer, 0, (int)length);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetShortPathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetShortPathName(string longPath, [Out] char[] shortPath, uint bufferLength);

    /// <summary>Returns at most 3 bytes a read.</summary>
    private sealed class TrickleStream(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 3));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 3)]);
    }

    /// <summary>Throws the given exception on any read or write.</summary>
    private sealed class FailingStream(Exception failure) : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw failure;

        public override int Read(Span<byte> buffer) => throw failure;

        public override void Write(byte[] buffer, int offset, int count) => throw failure;

        public override void Write(ReadOnlySpan<byte> buffer) => throw failure;
    }

    /// <summary>A stderr that cannot be written.</summary>
    private sealed class FailingWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("stderr closed");
    }

    /// <summary>Gives the start of a hook input, then fails.</summary>
    private sealed class BrokenStream() : MemoryStream("{\"tool_name\":\"Read\""u8.ToArray())
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            return read > 0 ? read : throw new IOException("The pipe is broken.");
        }
    }

    /// <summary>A fresh temporary folder, deleted on dispose.</summary>
    private sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "swagent-shim-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
