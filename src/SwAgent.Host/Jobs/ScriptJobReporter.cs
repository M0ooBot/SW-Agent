using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Logging;
using SwAgent.Host.Verification;

namespace SwAgent.Host.Jobs;

internal sealed class ScriptJobReporter(JobId id, IWorkerLog log, Action<IpcMessage> send, VerifiedReadContext context,
    Action<VerifiedReadFinding> report) : IScriptReporter
{
    public void Log(string line) => Safely(() =>
    {
        var text = Bounded(line).ReplaceLineEndings(" ").Trim();
        if (text.Length == 0)
            return;
        log.Event("script.progress", $"{id} {text}");
        send(new ProgressMessage(id, text.Length <= ProgressMessage.MaxLine ? text : text[..ProgressMessage.MaxLine]));
    });

    public void Wrote(string path) => Safely(() => context.ReportWrite(Bounded(path)));

    public void Modified(string path) => Wrote(path);

    public void Skipped(string path, string why) => Safely(() =>
        report(new("scriptSkipped", Bounded(path), Bounded(why))));

    public void Failed(string path, string error) => Safely(() =>
        report(new("scriptFailed", Bounded(path), Bounded(error))));

    private static string Bounded(string? value) => value is null ? string.Empty :
        value.Length <= 4096 ? value : value[..4096];

    private static void Safely(Action action)
    {
        try { action(); }
#pragma warning disable CA1031 // The reporter must never interrupt script execution.
        catch (Exception) { }
#pragma warning restore CA1031
    }
}
