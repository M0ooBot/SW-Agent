#if DEBUG
using System.Globalization;
using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Threading;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Worker;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Tray;

internal sealed partial class TrayIcon
{
    private void RegisterSaveSetStopAcceptance()
    {
        var mode = Environment.GetEnvironmentVariable("SW_AGENT_TEST_SAVE_SET_CONTROL");
        if (_host.TestCommands is not { } commands || _instance is not { Length: 23 } name ||
            !name.StartsWith("e3saveset", StringComparison.Ordinal) || !name[9..].All(char.IsAsciiHexDigitLower) ||
            mode is not ("pause-release" or "pause-stop" or "pause-force"))
            return;
        var fixture = Path.Combine(@"C:\SwAgentSpikes", name);
        var bin = Path.Combine(fixture, "bin");
        var data = Path.Combine(fixture, "p", "AppData", "Local", "SwAgentData-" + name);
        var config = _host.UserSlot.Config;
        if (config.PinRefused is null || config.AllowedOnly is not [var target] ||
            config.Supervisor.Launch.Arguments is not ["--instance", var configuredName, "--sw-pid", var configuredPid] ||
            configuredName != name || configuredPid != target.Pid.ToString(CultureInfo.InvariantCulture) ||
            !SamePath(Environment.ProcessPath, Path.Combine(bin, "SwAgent.Bridge.exe")) ||
            !SamePath(_host.DataRootPath, data))
            return;

        commands.Add("save-set-attachment", (args, _) =>
        {
            if (args is not [var generation] || !ScopedWorker(generation, out var worker))
                return Task.FromResult(TestCommandOutcome.Fail("The exact disposable worker and startup generation restriction did not verify."));
            return Task.FromResult(TestCommandOutcome.Answer(JsonSerializer.Serialize(new
            {
                bridgePid = Environment.ProcessId,
                cadPid = target.Pid,
                cadStartTicks = target.Start.UtcTicks.ToString(CultureInfo.InvariantCulture),
                workerGeneration = generation,
                worker,
            }, JsonSerializerOptions.Web)));
        });
        commands.Add("save-set-control", async (args, cancel) =>
        {
            if (args is not [var action, var change, var jobText, var generation] || !JobId.TryParse(jobText, out var job) ||
                change.Length != 28 || !change.StartsWith("c_", StringComparison.Ordinal) ||
                !change[2..].All(char.IsAsciiLetterOrDigit) ||
                !AllowsSaveSetAcceptanceAction(mode, action))
                return TestCommandOutcome.Fail("The armed action, exact change, act job and worker generation are required.");
            return await _dispatcher.InvokeAsync(async () =>
            {
                if (!ScopedWorker(generation, out var worker) || worker is null || !IsCurrent(change, job, generation))
                    return TestCommandOutcome.Fail("The exact approved disposable save set is no longer at its armed control.");
                bool StillCurrent() => ScopedWorker(generation, out var current) && current == worker &&
                    IsCurrent(change, job, generation);
                return await InvokeStopControlAsync(action, change, job, StillCurrent, cancel, worker).ConfigureAwait(true);
            }, DispatcherPriority.Normal, cancel).Task.Unwrap().ConfigureAwait(false);
        });

        bool ScopedWorker(string generation, out SaveSetWorker? worker)
        {
            worker = null;
            var snapshot = _host.Supervisor.Snapshot();
            if (!MatchesSaveSetAttachment(snapshot, target, generation) || snapshot.WorkerPid is not { } pid)
                return false;
            try
            {
                using var process = Process.GetProcessById(pid);
                var image = process.MainModule?.FileName;
                if (!SamePath(image, Path.Combine(bin, "worker", "SwAgent.Host.exe")))
                    return false;
                worker = new(pid, process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture), image!);
                return true;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        bool IsCurrent(string change, JobId job, string generation)
        {
            var snapshot = _host.Supervisor.Snapshot();
            return MatchesSaveSetAttachment(snapshot, target, generation) && snapshot.RunningJob == job &&
                _notificationJob == (job, generation) &&
                _host.Changes.SlotStatus is { Stage: "acting" } held && held.ChangeId == change &&
                MatchesSaveSetArm(_host.Changes.Find(change), target, job, mode,
                    Path.Combine(data, "save-set-acceptance", change + ".entered"));
        }
    }

    internal static bool AllowsSaveSetAcceptanceAction(string mode, string action) => mode switch
    {
        "pause-release" => action == "Release",
        "pause-stop" => action == "Stop",
        "pause-force" => action is "Stop" or "ForceNotification" or "ConfirmForce",
        _ => false,
    };

    internal static bool MatchesSaveSetAttachment(SupervisorSnapshot snapshot, InstanceRef target, string generation) =>
        snapshot.WorkerGeneration == generation && snapshot.Attached == target &&
        snapshot.Selection is { AllowedOnly: [var allowed] } && allowed == target && !snapshot.SelectionPending;

    private static bool MatchesSaveSetArm(ChangeRecord? record, InstanceRef target, JobId job, string mode, string path)
    {
        if (record is not { Approval: { } payload, Stage: ChangeStage.Acting } ||
            record.Instance.Pid != target.Pid || record.Instance.Started != target.Start ||
            record.QueueJobs?.Where(row => row.ChangeStage == "act").ToArray() is not [var act] ||
            act.JobId != job.ToString() || act.WorkerDispatched != true)
            return false;
        try
        {
            var approval = AgentWriteActRequest.Parse(payload);
            if (approval.ChangeId != record.Id || approval.OwnerSessionId != record.Owner.SessionId ||
                approval.Plan.Route != AgentWritePlan.FirstSaveSet ||
                AgentFirstSaveSetScope.Read(approval.Plan, requirePartEvidence: true).Targets is not [_, _, var last])
                return false;
            using var input = File.OpenRead(path);
            if (input.Length > 2048)
                return false;
            using var json = JsonDocument.Parse(input);
            var arm = json.RootElement;
            return arm.GetProperty("mode").GetString() == "beforeSaveAs" && arm.GetProperty("mutation").GetString() == mode &&
                arm.GetProperty("planHash").GetString() == approval.PlanHash && arm.GetProperty("nonce").GetString() == approval.Nonce &&
                arm.GetProperty("pid").GetInt32() == target.Pid &&
                arm.GetProperty("started").TryGetDateTimeOffset(out var started) && started == target.Start &&
                arm.GetProperty("documentRef").GetString() == last.Document.DocumentRef;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return false;
        }
    }

    private static bool SamePath(string? actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private sealed record SaveSetWorker(int Pid, string StartTicks, string Image);
}
#endif
