using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Query;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// SPEC/01 §7.1, §8.1, §14 item 15 (DESIGN.md §9, spike 8): a SolidWorks document on the WSL file
/// system (<c>\\wsl.localhost\…</c>, <c>\\wsl$\…</c>, or a WSL caller's <c>/home/…</c>) is refused with
/// <c>invalid_argument</c> naming the path, by Kit's path resolution, so the read tools and
/// <c>sw_query</c> both get it, before anything is asked of SolidWorks; the hidden open refuses it again.
/// The stand-in SolidWorks answers nothing: any call to it would fail the job another way.
/// </summary>
public sealed class WslFileSystemRefusalTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);
    private static readonly CallerInfo Ubuntu = CallerInfo.Wsl("Ubuntu");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly StaRunner _sta = new("test STA", new ComMessageFilter());
    private readonly FakeFinder _finder = new();
    private readonly TestLog _log = new();
    private readonly SolidWorksConnection _connection;

    public WslFileSystemRefusalTests()
    {
        _connection = new SolidWorksConnection(_sta, _finder, null, _log, (_, _) => null);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string, string> Tools => new()
    {
        { "sw_feature_tree", "/home/me/parts/a.SLDPRT", "wsl" },
        { "sw_feature_tree", "/home/me/parts/a.SLDASM", "wsl" },
        { "sw_feature_tree", "/home/me/parts/a.SLDDRW", "wsl" },
        { "sw_references", "/home/me/parts/a.SLDASM", "wsl" },
        { "sw_feature_tree", @"\\wsl.localhost\Ubuntu\home\me\a.SLDPRT", "wsl" },
        { "sw_references", @"\\wsl$\Ubuntu\home\me\a.SLDASM", "wsl" },
        { "sw_feature_tree", @"\\wsl.localhost\Ubuntu\home\me\a.SLDDRW", "windows" },
        { "sw_references", @"\\wsl$\Ubuntu\home\me\a.SLDASM", "windows" },
        { "sw_feature_tree", "//wsl.localhost/Ubuntu/home/me/a.SLDPRT", "windows" },
    };

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task A_read_tool_refuses_a_document_on_the_wsl_file_system_before_asking_solidworks(string tool, string file, string caller)
    {
        await AttachStandInAsync();

        var result = await RunAsync(new RunMessage(JobId.New(), JobKind.Tool, JsonSerializer.SerializeToElement(new { file }), caller == "wsl" ? Ubuntu : CallerInfo.Windows, new JobDeadlines(30_000, 600_000), tool));

        Assert.Equal(ErrorCode.InvalidArgument, result.Error?.Code);
        Assert.Contains("is on the WSL file system", result.Error!.Message, StringComparison.Ordinal);
        Assert.Contains(@"SolidWorks does not resolve references reliably on the WSL file system (through \\wsl.localhost not at all", result.Error.Message, StringComparison.Ordinal);
        Assert.Contains("Copy the files to a Windows drive", result.Error.Message, StringComparison.Ordinal);
        Assert.Contains(caller == "wsl" ? "/mnt/c/" : @"C:\", result.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith("hidden.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_refusal_names_the_path_as_the_caller_writes_it()
    {
        await AttachStandInAsync();

        var fromWsl = await RunAsync(Tool("sw_feature_tree", "/home/me/parts/a.SLDASM", Ubuntu));
        var fromWindows = await RunAsync(Tool("sw_feature_tree", @"\\wsl$\Ubuntu\home\me\a.SLDASM", CallerInfo.Windows));

        Assert.StartsWith("'/home/me/parts/a.SLDASM' is on the WSL file system.", fromWsl.Error!.Message, StringComparison.Ordinal);
        Assert.StartsWith(@"'\\wsl$\Ubuntu\home\me\a.SLDASM' is on the WSL file system.", fromWindows.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_windows_drive_path_from_wsl_is_not_refused_as_wsl()
    {
        await AttachStandInAsync();
        var missing = "/mnt/c/no-such-folder-" + Guid.NewGuid().ToString("N") + "/a.SLDPRT";

        var result = await RunAsync(Tool("sw_references", missing, Ubuntu));

        Assert.Equal(ErrorCode.InvalidArgument, result.Error?.Code);
        Assert.Contains("does not exist", result.Error!.Message, StringComparison.Ordinal); // it got past the WSL check
        Assert.DoesNotContain("WSL file system", result.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_path_whose_place_cannot_be_verified_is_refused_too()
    {
        await AttachStandInAsync();
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var unused = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => (char)c).First(c => !used.Contains(c));

        var result = await RunAsync(Tool("sw_feature_tree", $@"{unused}:\Work\a.SLDPRT", CallerInfo.Windows));

        Assert.Equal(ErrorCode.InvalidArgument, result.Error?.Code);
        Assert.Contains("could not verify the path is not on the WSL file system", result.Error!.Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", result.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_log.Lines, l => l.StartsWith("hidden.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Read.FeatureTree(\"/home/me/a.sldprt\")", "/home/me/a.sldprt")]
    [InlineData("Read.References(\"/home/me/a.sldasm\")", "/home/me/a.sldasm")]
    [InlineData("Read.Properties(\"/home/me/a.slddrw\")", "/home/me/a.slddrw")]
    [InlineData("Read.Configurations(@\"\\\\wsl.localhost\\Ubuntu\\home\\me\\a.sldprt\")", "/home/me/a.sldprt")]
    [InlineData("Read.FeatureTree(@\"\\\\wsl$\\Ubuntu\\home\\me\\a.sldasm\")", "/home/me/a.sldasm")]
    public void A_query_passing_such_a_path_to_kit_is_refused_the_same_way(string code, string named)
    {
        // The runtime has no SolidWorks: getting as far as asking for it would fail differently.
        var error = Queries.RunFails(code, new FakeKitRuntime(CallerContext.Wsl("Ubuntu")));

        Assert.Equal(ErrorCode.InvalidArgument, error.Code);
        Assert.StartsWith($"'{named}' is on the WSL file system.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_windows_callers_query_is_refused_too()
    {
        var error = Queries.RunFails("Read.References(@\"\\\\wsl$\\Ubuntu\\a.sldasm\")", new FakeKitRuntime());

        Assert.Equal(ErrorCode.InvalidArgument, error.Code);
        Assert.Contains(@"'\\wsl$\Ubuntu\a.sldasm' is on the WSL file system", error.Message, StringComparison.Ordinal);
        Assert.Contains(@"for example under C:\)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_hidden_open_refuses_it_again_as_a_backstop()
    {
        var hiddenOpens = 0;
        var runtime = new JobKitRuntime(
            () => throw new InvalidOperationException("no SolidWorks is asked for"),
            CallerContext.Wsl("Ubuntu"),
            _ =>
            {
                hiddenOpens++;
                throw new InvalidOperationException("no hidden open is made");
            },
            CancellationToken.None);

        var refused = Assert.ThrowsAny<ArgumentException>(() => runtime.WithHidden<int>(SwPath.From("/home/me/a.SLDASM", CallerContext.Wsl("Ubuntu")), _ => 0));

        Assert.StartsWith("'/home/me/a.SLDASM' is on the WSL file system.", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, hiddenOpens);
    }

    public void Dispose()
    {
        _connection.Dispose();
        _sta.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private async Task AttachStandInAsync()
    {
        _finder.Next(new AttachedInstance(4242, new DateTimeOffset(2026, 11, 18, 8, 0, 0, TimeSpan.Zero), "34.0.0", StandIn.Create<ISldWorks>()));
        Assert.True(await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct));
    }

    private static RunMessage Tool(string tool, string file, CallerInfo caller) =>
        new(JobId.New(), JobKind.Tool, JsonSerializer.SerializeToElement(new { file }), caller, new JobDeadlines(30_000, 600_000), tool);

    private Task<ResultMessage> RunAsync(RunMessage run)
    {
        var dataRoot = new DataRoot(_root);
        var states = new InstanceStateProvider(dataRoot, _log, TimeProvider.System, (_, _) => true);
        var runner = new JobRunner(new JobRunnerServices(_sta, _connection, states.For, ReadTools.Create(testSleepJob: false), _log, TimeProvider.System, dataRoot, _ => { }));
        return runner.RunAsync(run, Ct).WaitAsync(Generous, Ct);
    }
}
