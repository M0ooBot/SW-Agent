using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Host.Jobs;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>
/// The Kit save of an unrestricted snippet (SPEC/11 §7.2 item 3), also in the session a refused save leaves behind: SolidWorks
/// writes the file, reports the save as a copy and keeps the save flag set (docs/spikes/16-save-veto-state.md).
/// </summary>
public sealed class UnrestrictedKitSaveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("swagent-kitsave-").FullName;

    public interface IPartModel : ModelDoc2, PartDoc;

    /// <summary>A part that raises no events.</summary>
    public interface ISilentPart : ModelDoc2, IPartDoc;

    /// <summary>What one Save3 of the stand-in does.</summary>
    private sealed record Save3(bool Returns = true, int Errors = 0, bool Writes = true, bool Clears = false, int? Notice = 3,
        string? NoticeFile = null, bool Deletes = false);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public Task A_written_save_reported_as_a_copy_of_the_own_path_passes_and_says_the_document_stays_unsaved(bool otherSpelling,
        bool dirtyBefore, bool byPath) => OnSta(() =>
    {
        var part = new Part(_root, dirtyBefore);
        part.Next = new(NoticeFile: otherSpelling ? part.Path.ToUpperInvariant().Replace('\\', '/') : null);
        if (byPath)
            part.SaveByPath();
        else
            part.Save();

        var finding = Assert.Single(part.Findings);
        Assert.Equal("kitSave", finding.Kind);
        Assert.Contains("still shows the document as unsaved", finding.Detail, StringComparison.Ordinal);
        Assert.Contains("for the user to decide", finding.Detail, StringComparison.Ordinal);
        Assert.Equal(0, part.Listeners);
    });

    [Fact]
    public Task An_ordinary_save_says_nothing_of_it() => OnSta(() =>
    {
        var part = new Part(_root) { Next = new(Clears: true, Notice: 1) };
        part.Save();

        Assert.Equal("Saved a declared target to its own path and checked the document and file.", Assert.Single(part.Findings).Detail);
        Assert.Equal(0, part.Listeners);
    });

    [Theory]
    [InlineData("another path")]
    [InlineData("no notice")]
    [InlineData("a plain save notice")]
    public Task A_save_that_leaves_the_flag_set_without_the_copy_notice_for_its_path_fails(string what) => OnSta(() =>
    {
        var part = new Part(_root);
        part.Next = what switch
        {
            "another path" => new(NoticeFile: Path.Combine(_root, "other.SLDPRT")),
            "no notice" => new(Notice: null),
            _ => new(Notice: 1),
        };
        Fails(part, "still unsaved True). The file was written.");
    });

    [Theory]
    [InlineData((int)swDocumentTypes_e.swDocASSEMBLY)]
    [InlineData((int)swDocumentTypes_e.swDocDRAWING)]
    public Task Only_a_part_passes_with_the_flag_set(int type) => OnSta(() =>
        Fails(new Part(_root, type: type), "still unsaved True). The file was written."));

    [Fact]
    public Task A_file_missing_after_the_save_is_not_a_written_one() => OnSta(() =>
        Fails(new Part(_root) { Next = new(Deletes: true) }, "The file was not written"));

    [Fact]
    public Task The_listener_of_the_job_stays() => OnSta(() =>
    {
        var part = new Part(_root);
        part.Listen();
        part.Save();

        Assert.Equal(1, part.Listeners);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_document_that_cannot_be_listened_to_is_judged_by_the_flag(bool clears) => OnSta(() =>
    {
        var part = new Part(_root, listens: false) { Next = new(Clears: clears) };
        if (clears)
            part.Save();
        else
            Assert.Throws<IOException>(part.Save);
    });

    [Fact]
    public Task A_listener_that_fails_to_stop_does_not_fail_the_save() => OnSta(() =>
    {
        var part = new Part(_root, stops: false) { Next = new(Clears: true) };
        part.Save();

        Assert.Single(part.Findings);
    });

    [Fact]
    public Task A_notice_of_an_earlier_save_does_not_count() => OnSta(() =>
    {
        var part = new Part(_root);
        part.Save();
        part.Next = new(Notice: null);

        Assert.Throws<IOException>(part.Save);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_file_that_was_not_written_fails_whatever_the_notice_says(bool dirtyBefore) => OnSta(() =>
    {
        var part = new Part(_root, dirtyBefore) { Next = new(Writes: false) };
        Fails(part, "The file was not written");
    });

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public Task A_save_SolidWorks_says_failed_fails_with_the_notice_too(bool returns, int errors) => OnSta(() =>
    {
        var part = new Part(_root) { Next = new(Returns: returns, Errors: errors) };
        Fails(part, "did not check out");
    });

    private static void Fails(Part part, string says)
    {
        var error = Assert.Throws<IOException>(part.Save);
        Assert.Contains(says, error.Message, StringComparison.Ordinal);
        Assert.Empty(part.Findings);
        Assert.Equal(0, part.Listeners);
    }

    private static async Task OnSta(Action action)
    {
        using var sta = new StaRunner("kit save fixture", new ComMessageFilter());
        await sta.RunAsync(action).WaitAsync(Ct);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Part
    {
        private readonly List<Delegate> _handlers = [];
        private readonly ModelDoc2 _model;
        private readonly UnrestrictedKitRuntime _kit;
        private bool _dirty;

        internal Part(string root, bool dirty = true, int type = (int)swDocumentTypes_e.swDocPART, bool listens = true,
            bool stops = true)
        {
            _dirty = dirty;
            Path = System.IO.Path.Combine(root, "part.SLDPRT");
            File.WriteAllText(Path, "saved");
            File.SetLastWriteTimeUtc(Path, DateTime.UtcNow.AddHours(-1));
            var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
            var manager = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => configuration));
            (string, Func<object?[], object?>)[] answers =
            [
                ("GetType", _ => type), ("GetTitle", _ => "part"), ("GetPathName", _ => Path),
                ("GetSaveFlag", _ => _dirty), ("GetUpdateStamp", _ => 1), ("get_Visible", _ => true),
                ("get_ConfigurationManager", _ => manager), ("GetActiveConfiguration", _ => configuration),
                ("add_FileSavePostNotify", args => { _handlers.Add((Delegate)args[0]!); return null; }),
                ("remove_FileSavePostNotify", args =>
                {
                    if (!stops)
                        throw new ArgumentException("It does not stop.");
                    _handlers.Remove((Delegate)args[0]!);
                    return null;
                }),
                ("Save3", args =>
                {
                    if (Next.Writes)
                        File.SetLastWriteTimeUtc(Path, File.GetLastWriteTimeUtc(Path).AddMinutes(1));
                    _dirty = !Next.Clears;
                    if (Next.Notice is { } type)
                    {
                        foreach (var handler in _handlers.ToArray())
                            handler.DynamicInvoke(type, Next.NoticeFile ?? Path);
                    }
                    if (Next.Deletes)
                        File.Delete(Path);
                    args[1] = Next.Errors;
                    return Next.Returns;
                }),
            ];
            _model = listens ? StandIn.Create<IPartModel>(answers) : StandIn.Create<ISilentPart>(answers);
            var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => new object[] { _model }));
            var state = AgentDocuments.Observe(app, _model);
            var request = new UnrestrictedSnippetRequest(new(42, DateTimeOffset.UnixEpoch), "test-worker", "-", "Fixture.", [Path], null, [],
                10, "session-1");
            _kit = new(null!, app, new(request, "34.0.0", [state], [], [state]), null!, () => true, Findings.Add, Ct);
        }

        internal string Path { get; }
        internal Save3 Next { get; set; } = new();
        internal List<JobFinding> Findings { get; } = [];
        internal int Listeners => _handlers.Count;

        internal void Save() => _kit.Save(_model);

        internal void SaveByPath() => _kit.SaveOpenPart(SwPath.From(Path, CallerContext.Windows));

        internal void Listen() => _handlers.Add((Func<int, string, int>)((_, _) => 0));
    }
}
