using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Extensions;
using SwAgent.Host.Connection;
using SwAgent.Host.Jobs;
using SwAgent.Host.Journal;
using SwAgent.Host.Query;
using SwAgent.Host.Sta;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>A stand-in application whose events a verified read can subscribe to.</summary>
internal interface EventedApp : ISldWorks, DSldWorksEvents_Event;

/// <summary>SPEC/11 §6.1 item 8 through the job runner: the refusal, the observed note and a read's ctx.Document.</summary>
public sealed class ReadDocumentJobTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Host.Tests", Guid.NewGuid().ToString("N"));
    private readonly StaRunner _sta = new("test STA", new ComMessageFilter());
    private readonly FakeFinder _finder = new();
    private readonly TestLog _log = new();
    private readonly QueryCache _cache = new(Query.Queries.Compiler);
    private readonly SolidWorksConnection _connection;

    public ReadDocumentJobTests() => _connection = new SolidWorksConnection(_sta, _finder, null, _log, (_, _) => null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _connection.Dispose();
        _sta.Dispose();
        _cache.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_verified_read_that_names_the_active_document_is_refused_before_it_runs()
    {
        await Attach();
        var (result, sent) = await Run("ctx.SetResult(((ModelDoc2)ctx.Sw.ActiveDoc).GetTitle());", ReadVerification.Verified, "doc:Part1");

        Assert.Equal(ErrorCode.PreflightFailed, result.Error?.Code);
        Assert.Equal(SafetyRules.ProofReadUncheckedDocument, result.Error?.RuleId);
        Assert.Equal(UncheckedDocumentAccess.Refusal(["ActiveDoc"]), result.Error?.Message);
        Assert.DoesNotContain(sent.OfType<PhaseMessage>(), phase => phase.Phase == JobPhase.Acting);
    }

    [Theory]
    [InlineData(ReadVerification.Verified)]
    [InlineData(ReadVerification.Observed)]
    public async Task A_read_s_ctx_Document_is_the_declared_one_not_the_active_one(ReadVerification verification)
    {
        await Attach();
        var (result, _) = await Run("ctx.SetResult(ctx.Document!.GetTitle());", verification, "doc:Part1");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("Part1", result.Value!.Value.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_Auto_ran_observed_for_the_rule_says_so()
    {
        await Attach();
        var (result, sent) = await Run("ctx.SetResult(((ModelDoc2)ctx.Sw.ActiveDoc).GetTitle() + \"|\" + ctx.Document!.GetTitle());",
            ReadVerification.Auto, "doc:Part1");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("Other|Part1", result.Value!.Value.GetRawText(), StringComparison.Ordinal);
        var note = Assert.Single(sent.OfType<FindingMessage>(), message => message.Finding.Kind == UncheckedDocumentAccess.AutoNoteKind);
        Assert.Equal(UncheckedDocumentAccess.AutoNote(["ActiveDoc"]), note.Finding.Detail);
    }

    [Fact]
    public async Task An_observed_read_that_loses_SolidWorks_still_says_it_ran_observed()
    {
        await Attach(loseDocuments: true);
        var (result, _) = await Run("ctx.SetResult(1);", ReadVerification.Observed, "doc:Part1");

        Assert.False(result.Ok);
        Assert.Equal(SafetyRules.ModeObservedRead, Assert.Single(result.Error!.Waivers!).RuleId);
    }

    // SPEC/11 §4.1: refused where an opened file cannot be watched (2024, or a revision that cannot be read), run elsewhere.
    [Theory]
    [InlineData("32.5.0", false)]
    [InlineData(null, false)]
    [InlineData("34.0.0", true)]
    public async Task An_extension_read_that_can_open_a_file_runs_only_where_an_open_is_heard(string? revision, bool runs)
    {
        await Attach(revision: () => revision);
        var (result, sent) = await RunExtension();

        if (runs)
        {
            Assert.True(result.Ok, result.Error?.Message);
        }
        else
        {
            Assert.Equal((ErrorCode.PreflightFailed, SafetyRules.ScopeReadExtensionOpen), (result.Error?.Code, result.Error?.RuleId));
            Assert.Equal(UncheckedDocumentAccess.ExtensionRefusal(["OpenDoc6"]), result.Error?.Message);
            Assert.DoesNotContain(sent.OfType<PhaseMessage>(), phase => phase.Phase == JobPhase.Acting);
        }
    }

    [Fact]
    public async Task An_extension_read_that_finds_SolidWorks_gone_says_so_and_drops_the_connection()
    {
        var gone = false;
        await Attach(revision: () => gone
            ? throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x800706BA))!
            : "32.5.0");
        gone = true;

        var (result, _) = await RunExtension();

        Assert.Equal(ErrorCode.SwLost, result.Error?.Code);
        Assert.Null(_connection.Instance);
    }

    [Fact]
    public async Task A_verified_read_does_not_choose_between_two_matching_documents()
    {
        await Attach();
        var (result, _) = await Run("ctx.SetResult(Kit.Docs.FindOpenDocument(\"Part\")?.GetTitle());", ReadVerification.Verified,
            "doc:Part1", "doc:Part2");

        Assert.False(result.Ok);
        Assert.Contains("matches several documents in the verified scope: Part1, Part2.", result.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_verified_read_still_finds_the_one_matching_document()
    {
        await Attach();
        var (result, _) = await Run("ctx.SetResult(Kit.Docs.FindOpenDocument(\"art1\")!.GetTitle());", ReadVerification.Verified,
            "doc:Part1", "doc:Part2");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("Part1", result.Value!.Value.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_verified_read_takes_the_exact_title_over_a_longer_one()
    {
        await Attach();
        var (result, _) = await Run("ctx.SetResult(Kit.Docs.FindOpenDocument(\"part1\")!.GetTitle() + \".\");", ReadVerification.Verified,
            "doc:Part10", "doc:Part1");

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("Part1.", result.Value!.Value.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    // An exact title beats a longer one that contains it, with the extension shown or hidden, in any case and either order.
    [InlineData("Part1", "Part1.SLDPRT|Part10.SLDPRT", 0)]
    [InlineData("part1.sldprt", "Part1.SLDPRT|Part10.SLDPRT", 0)]
    [InlineData("Part1", "Part10|Part1", 1)]
    [InlineData("Part1.SLDPRT", "Part1|Part10", 0)]
    // The part, not the drawing of the same name.
    [InlineData("Part1", "Part1 - Sheet1|Part1.SLDPRT", 1)]
    // No exact title: the one substring match.
    [InlineData("art10", "Part1|Part10", 1)]
    [InlineData("Sheet", "Part1 - Sheet1|Part1", 0)]
    [InlineData("Gear", "Part1|Part10", -1)]
    public void A_title_picks_the_exact_match_then_the_only_partial_one(string query, string titles, int expected)
    {
        var documents = Documents(titles);
        Assert.Same(expected < 0 ? null : documents[expected].Model,
            VerifiedScriptRuntime.ChooseByTitle(documents, query, path => path));
    }

    [Theory]
    [InlineData("Part", "Part1|Part10")]
    [InlineData("art1", "Part10|Part1")]
    public void Several_partial_matches_and_no_exact_one_are_refused_by_title(string query, string titles)
    {
        var error = Assert.ThrowsAny<ArgumentException>(() =>
            VerifiedScriptRuntime.ChooseByTitle(Documents(titles), query, path => path));
        Assert.Contains("matches several documents in the verified scope: Part1, Part10.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_documents_with_the_same_exact_title_are_refused_by_path()
    {
        (object Model, string Title, string Path)[] documents =
        [
            (new object(), "Part1", @"C:\a\Part1.SLDPRT"),
            (new object(), "Part1", @"C:\b\Part1.SLDASM"),
            (new object(), "Part10", @"C:\a\Part10.SLDPRT"),
        ];

        var error = Assert.ThrowsAny<ArgumentException>(() => VerifiedScriptRuntime.ChooseByTitle(documents, "Part1", path => path));

        Assert.Contains(@"is the title of several documents in the verified scope: C:\a\Part1.SLDPRT, C:\b\Part1.SLDASM.", error.Message,
            StringComparison.Ordinal);
        // With the extension the query is exact for one of them.
        Assert.Same(documents[1].Model, VerifiedScriptRuntime.ChooseByTitle(documents, "Part1.SLDASM", path => path));
    }

    private static (object Model, string Title, string Path)[] Documents(string titles) => [.. titles.Split('|').Select(title =>
        (new object(), title, @"C:\m\" + (title.Contains(" - ", StringComparison.Ordinal) ? "Part1.SLDDRW"
            : title.EndsWith(".SLDPRT", StringComparison.Ordinal) ? title : title + ".SLDPRT")))];

    // Untitled, empty parts; the active one is never a target.
    private async Task Attach(bool loseDocuments = false, Func<string?>? revision = null)
    {
        var other = Part("Other");
        object[] open = [Part("Part10"), Part("Part1"), Part("Part2"), other];
        var app = StandIn.Create<EventedApp>(
            // RPC_E_DISCONNECTED's sibling "the RPC server is unavailable": SolidWorks went away.
            ("GetDocuments", _ => loseDocuments
                ? throw System.Runtime.InteropServices.Marshal.GetExceptionForHR(unchecked((int)0x800706BA))!
                : open.ToArray()),
            ("GetDocumentCount", _ => open.Length),
            ("RevisionNumber", _ => revision?.Invoke()),
            ("get_ActiveDoc", _ => other),
            ("GetCurrentWorkingDirectory", _ => @"C:\"),
            ("GetDocumentVisible", _ => true));
        _finder.Next(FakeFinder.Instance() with { App = app });
        await _sta.RunAsync(_connection.TryAttach).WaitAsync(Generous, Ct);
    }

    private static ModelDoc2 Part(string title) => StandIn.Create<MeasuredPart>(
        ("get_ConfigurationManager", _ => StandIn.Create<ConfigurationManager>(
            ("get_ActiveConfiguration", _ => StandIn.Create<Configuration>(("get_Name", _ => "Default"))))),
        ("get_Extension", _ => StandIn.Create<ModelDocExtension>(
            ("GetDependencies", _ => null),
            ("get_CustomPropertyManager", _ => StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0))))),
        ("FirstFeature", _ => null),
        ("get_SelectionManager", _ => StandIn.Create<SelectionMgr>(("GetSelectedObjectCount2", _ => 0))),
        ("GetPathName", _ => ""),
        ("GetTitle", _ => title),
        ("GetType", _ => 1),
        ("get_Visible", _ => true),
        ("GetSaveFlag", _ => false),
        ("GetUpdateStamp", _ => 1));

    // An installed extension whose code names a member that can open a file and does nothing.
    private Task<(ResultMessage Result, List<IpcMessage> Sent)> RunExtension()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "extension")).FullName;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => !string.Equals(path, typeof(IExtensionJob).Assembly.Location, StringComparison.OrdinalIgnoreCase))
            .Append(typeof(IExtensionJob).Assembly.Location)
            .Select(path => MetadataReference.CreateFromFile(path));
        using (var stream = File.Create(Path.Combine(folder, "Entry.dll")))
        {
            var emitted = CSharpCompilation.Create("Entry", [CSharpSyntaxTree.ParseText("""
                using SwAgent.Extensions;
                namespace Tests;
                public sealed class Entry : IExtensionJob
                {
                    public void Run(ExtensionJobContext ctx) => System.GC.KeepAlive("OpenDoc6");
                }
                """, cancellationToken: Ct)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .Emit(stream, cancellationToken: Ct);
            Assert.True(emitted.Success, string.Join("; ", emitted.Diagnostics));
        }
        var job = JsonSerializer.SerializeToElement(new { });
        var extension = new ExtensionInvocation("test", "Test extension", "1.0.0", new string('a', 64), "unknown", "entry",
            "Tests.Entry", folder, "Entry.dll", WorkerLibraryFiles.Capture(folder), job, ExtensionInvocation.HashJob(job), [], false, []);
        return Send(new Dictionary<string, object>
        {
            ["verifiedSnippet"] = new Dictionary<string, object>
            {
                ["code"] = ExtensionInvocation.SourceStub, ["purpose"] = "Run an extension read", ["effects"] = "read-only",
                ["targets"] = new List<string> { "doc:Part1" },
            },
            ["extension"] = JsonSerializer.SerializeToElement(extension, JsonSerializerOptions.Web),
        });
    }

    private Task<(ResultMessage Result, List<IpcMessage> Sent)> Run(string code, ReadVerification verification, params string[] targets)
    {
        var payload = new Dictionary<string, object>
        {
            ["code"] = code, ["purpose"] = "Read a title", ["effects"] = "read-only", ["targets"] = targets,
        };
        if (verification != ReadVerification.Verified)
            payload["verification"] = verification.ToWire();
        return Send(payload);
    }

    private async Task<(ResultMessage Result, List<IpcMessage> Sent)> Send(Dictionary<string, object> payload)
    {
        var sent = new List<IpcMessage>();
        var dataRoot = new DataRoot(_root);
        var states = new InstanceStateProvider(dataRoot, _log, TimeProvider.System);
        var runner = new JobRunner(new JobRunnerServices(_sta, _connection, states.For, new Dictionary<string, IToolHandler>(), _log,
            TimeProvider.System, dataRoot, message =>
            {
                lock (sent)
                    sent.Add(message);
            })
        {
            Queries = _cache,
        });
        var result = await runner.RunAsync(new RunMessage(JobId.New(), JobKind.Snippet, JsonSerializer.SerializeToElement(payload),
            CallerInfo.Windows, new JobDeadlines(60_000, 600_000)), Ct).WaitAsync(Generous, Ct);
        lock (sent)
            return (result, [.. sent]);
    }
}
