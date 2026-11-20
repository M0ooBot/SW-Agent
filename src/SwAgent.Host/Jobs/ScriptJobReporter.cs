using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Host.Logging;
using SwAgent.Host.Verification;

namespace SwAgent.Host.Jobs;

internal sealed class ScriptJobReporter(JobId id, IWorkerLog log, Action<IpcMessage> send,
    Action<VerifiedReadFinding> report, Action<string>? recordProgress = null, bool distinguishFileClaims = false) : IScriptReporter
{
    internal const int ProgressLimit = 24;
    private readonly Lock _progressGate = new();
    private int _progress;

    public void Log(string line)
    {
        lock (_progressGate)
        {
            if (_progress <= ProgressLimit)
                Safely(() => SendProgress(line));
        }
    }

    private void SendProgress(string? line)
    {
        if (_progress == ProgressLimit)
        {
            _progress++;
            const string truncated = "Additional snippet progress was suppressed.";
            recordProgress?.Invoke(truncated);
            send(new ProgressMessage(id, truncated));
            return;
        }
        var text = SnippetWireLimits.Clip(line, ProgressMessage.MaxLine).ReplaceLineEndings(" ").Trim();
        if (text.Length == 0)
            return;
        _progress++;
        recordProgress?.Invoke(text);
        log.Event("script.progress", $"{id} {text}");
        send(new ProgressMessage(id, text));
    }

    public void Wrote(string path) => Safely(() => report(new("reportedWrite", path,
        distinguishFileClaims ? "The script reported creating this file." : "The read reported a write.")));

    public void Modified(string path)
    {
        if (distinguishFileClaims)
            Safely(() => report(new("reportedModification", path, "The script reported modifying this file.")));
        else
            Wrote(path);
    }

    public void Skipped(string path, string why) => Safely(() =>
        report(new("scriptSkipped", path, why)));

    public void Failed(string path, string error) => Safely(() =>
        report(new("scriptFailed", path, error)));

    private static void Safely(Action action)
    {
        try { action(); }
#pragma warning disable CA1031 // The reporter must never interrupt script execution.
        catch (Exception) { }
#pragma warning restore CA1031
    }
}
