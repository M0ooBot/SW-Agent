using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class ScriptJobReportingTests
{
    [Fact]
    public void Progress_flood_produces_only_bounded_messages_and_one_notice()
    {
        var messages = new List<IpcMessage>();
        var models = new Dictionary<string, ModelDoc2>();
        var context = new VerifiedReadContext(models, models, new Dictionary<string, string>(),
            new ReadScope([], [], [], []), _ => { });
        var reporter = new ScriptJobReporter(JobId.New(), new TestLog(), messages.Add, context, context.ReportFinding);
        var text = new string('x', 50_000);
        for (var index = 0; index < 20_000; index++)
            reporter.Log(text);
        Assert.Equal(ScriptJobReporter.ProgressLimit + 1, messages.Count);
        Assert.Equal("Additional snippet progress was suppressed.", Assert.IsType<ProgressMessage>(messages[^1]).Line);
        Assert.All(messages, message => message.Validate());
    }

    [Fact]
    public void A_report_flood_preserves_sticky_write_and_nonblank_callback_diagnosis()
    {
        var emitted = new List<VerifiedReadFinding>();
        var reports = new VerifiedReadFindings(path => path, emitted.Add);
        var text = new string('x', 50_000);
        for (var index = 0; index < 20_000; index++)
            reports.Add(new("scriptSkipped", index.ToString(System.Globalization.CultureInfo.InvariantCulture), text));
        reports.Add(new("reportedWrite", text, text));
        reports.Add(new("callbackFailed", "", VerifiedReadFindings.Diagnosis(new InvalidOperationException(""))));

        Assert.True(reports.Failed);
        Assert.Equal(emitted, reports.Items);
        Assert.InRange(emitted.Count, 3, SnippetWireLimits.MaxFindings);
        Assert.Single(emitted, row => row.Kind == "findingsOverflow");
        Assert.Single(emitted, row => row.Kind == "reportedWrite");
        Assert.Equal("InvalidOperationException", Assert.Single(emitted, row => row.Kind == "callbackFailed").Evidence);
        Assert.All(emitted, row => new FindingMessage(JobId.New(), new JobFinding(row.Kind, row.Identity, row.Evidence)).Validate());
    }
}
