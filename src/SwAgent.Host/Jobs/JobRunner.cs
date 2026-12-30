using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Interop;
using SwAgent.Host.Journal;
using SwAgent.Host.Logging;
using SwAgent.Host.Query;
using SwAgent.Host.Sta;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Core.Timing;

namespace SwAgent.Host.Jobs;

/// <summary>What a <see cref="JobRunner"/> needs.</summary>
/// <param name="Sta">The STA thread jobs run on.</param>
/// <param name="Connection">The SolidWorks connection.</param>
/// <param name="StateFor">The journal and leftovers of an attached instance (called on the STA thread).</param>
/// <param name="Tools">The tools by name.</param>
/// <param name="Log">The worker log.</param>
/// <param name="Time">The clock.</param>
/// <param name="DataRoot">Where truncated results are written.</param>
/// <param name="Send">Posts a message to the bridge (never blocks).</param>
/// <param name="TestDelayOpen">Debug builds, <c>--test-delay-open</c>: how long each hidden open is held.</param>
internal sealed record JobRunnerServices(
    StaRunner Sta,
    SolidWorksConnection Connection,
    Func<AttachedInstance, InstanceState> StateFor,
    IReadOnlyDictionary<string, IToolHandler> Tools,
    IWorkerLog Log,
    TimeProvider Time,
    DataRoot DataRoot,
    Action<IpcMessage> Send,
    TimeSpan TestDelayOpen = default)
{
    /// <summary>The Debug acceptance hold before model work, outside the visibility mutex.</summary>
    public TimeSpan TestDelayWork { get; init; }
    internal Action? ExtensionJobStarted { get; init; }

    /// <summary>Signals input release for the current job without requesting cancellation.</summary>
    public CancellationToken ReleaseInput { get; init; }

    internal BridgeJobClock? BridgeClock { get; init; }

    /// <summary>The compiled-query cache <c>sw_query</c> compiles through; without one, queries are refused.</summary>
    public QueryCache? Queries { get; init; }

    internal SlotId Slot { get; init; } = SlotId.User;
    internal string? AgentWriteGeneration { get; init; }
    internal string? WorkerGeneration { get; init; }

    internal bool StudyCaptures { get; init; }
    internal bool StudyVariants { get; init; }
    internal bool LivePartWrites { get; init; }
    internal bool PairedStandaloneWrites { get; init; }
    internal bool LoadedChildWrites { get; init; }
    internal bool LoadedAssemblyRestores { get; init; }
    internal bool LivePartSaves { get; init; }
    internal bool OpenPartVersionUpgrades { get; init; }
    internal bool CreatedPartWrites { get; init; }
    internal bool CreatedDocumentTypeWrites { get; init; }
    internal bool QualifiedAssemblyWrites { get; init; }
    internal bool QualifiedPartWrites { get; init; }
    internal bool QualifiedDrawingWrites { get; init; }
    internal bool ClosedRecipePorts { get; init; }
    internal bool OpenConfigurationSplits { get; init; }
    internal bool ClosedPartUpgrades { get; init; }
    internal bool FirstSaveWrites { get; init; }
    internal bool FirstSaveOverwrites { get; init; }
    internal bool FirstSaveResumes { get; init; }

    /// <summary>The bridge's durable write boundary gate. A worker without this channel cannot act.</summary>
    public Func<WriteBoundaryIdentity, WriteBoundaryStage, WriteBoundaryStage, CancellationToken, Task>? AcknowledgeWriteBoundary { get; init; }

    /// <summary>
    /// Whether <c>run {kind: "test"}</c> is served (SPEC/02 §7.3): Debug builds only; a Release worker
    /// answers <c>invalid_argument</c>.
    /// </summary>
    public bool TestJobsAllowed { get; init; }

    /// <summary>The settings calls of an attached instance, for the test jobs (STA thread).</summary>
    public Func<AttachedInstance, ISolidWorksSettings> SettingsFor { get; init; } = instance => new SldWorksSettings((ISldWorks)instance.App);

    /// <summary>
    /// Asked on the STA thread, right before the job's SolidWorks work: whether a replay owns
    /// SolidWorks now (one started by an attach queued ahead of the job). When it does, the job is
    /// refused <c>sw_busy</c> without touching SolidWorks.
    /// </summary>
    public Func<bool>? ReplayRunning { get; init; }
}

/// <summary>
/// Runs one job (SPEC/01 §5.1, §5.3, §8.2): a tool, or an <c>sw_query</c>, on the STA thread with
/// the job's <see cref="IKitRuntime"/> installed, reporting its phases; classifies a failure; caps
/// the value and writes the full one to <c>results\&amp;lt;jobId&amp;gt;.json</c> when cut. A query is
/// compiled first, off the STA thread (the compile waits for the compile server, and a wait on the
/// STA would pump messages and let COM re-enter), then run, materialised and turned into JSON on
/// the STA. The bridge enforces the deadlines (compile time counts in the compute deadline); the
/// worker honours the job's cancellation at every step: while compiling, before the run, in every
/// <c>Kit.Read</c> call, and while the value is walked.
/// </summary>
internal sealed partial class JobRunner(JobRunnerServices services)
{
    private const string NoSolidWorks = "No usable SolidWorks (2024 or newer) is running. Ask the user to start it.";

    private int _faultsFailing; // RPC_E_SERVERFAULTs this job's failure was classified from (Lost); a runner serves one job
    private int _faultsSeen; // RPC_E_SERVERFAULTs any COM check saw in this job's STA work, caught and carried on past included
    private string? _documentClosed; // what to say of a document closed under this job, once Lost found SolidWorks still there
    private AttachedInstance? _closedUnder; // the SolidWorks that answered then
    private bool _lostAnswered; // Lost found it gone once: it is not asked again

    // How long a SolidWorks that answered is given to show that it was exiting.
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(2);

    /// <summary>Why a job is refused while a replay owns SolidWorks.</summary>
    internal const string ReplayRunningMessage = "The worker is setting SolidWorks back after an earlier stopped call; try again in a moment.";

    /// <summary>Runs <paramref name="run"/> and returns its result message (phases are sent on the way).</summary>
    /// <param name="run">The job.</param>
    /// <param name="cancel">The job's cancellation (<c>cancel</c> from the bridge, or shutdown).</param>
    /// <returns>The result to send.</returns>
    public async Task<ResultMessage> RunAsync(RunMessage run, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(run);
        var total = Stopwatch.StartNew();
        var findings = new List<JobFinding>();
        var result = run.Kind switch
        {
            JobKind.Query or JobKind.Snippet => await RunCompiledAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool is AgentWriteRequest.Tool or AgentWriteActRequest.Tool =>
                await RunAgentWriteAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool is UnrestrictedSnippetRequest.Tool or UnrestrictedSnippetActRequest.Tool =>
                await RunUnrestrictedAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool is AgentDocumentTools.Describe or AgentDocumentTools.Checkpoint or
                AgentDocumentTools.CleanupPreflight or AgentDocumentTools.CleanupAct =>
                await RunOnStaAsync(run, total, () => ExecuteAgentDocumentTool(run, total, findings, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool is AgentDiskRestoreRequest.Tool or AgentDiskRestoreActRequest.Tool =>
                await RunOnStaAsync(run, total, () => ExecuteDiskRestore(run, total, findings, cancel)).ConfigureAwait(false),
            JobKind.Test when !services.TestJobsAllowed => Failed(run, new JobError(ErrorCode.InvalidArgument, "Test jobs (run kind \"test\") exist in Debug builds only."), new JobTiming(0, 0, 0, total.ElapsedMilliseconds)),
#if HOLD_OFF_PROBE
            JobKind.Test when PrivateWriteProbeCode(run.Payload) is { } probeCode =>
                await RunPrivateWriteProbeAsync(run, total, probeCode, cancel).ConfigureAwait(false),
#endif
            JobKind.Test => await RunOnStaAsync(run, total, () => ExecuteTest(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == WritePreflightRequest.Tool => await RunOnStaAsync(run, total, () => ExecuteWritePreflight(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool is UpgradeTargetInspection.Tool or DocumentWriteInspection.Tool or ConfigurationSplitInspection.Tool or OpenPartVersionUpgrade.RouteTool => await RunOnStaAsync(run, total,
                () => ExecuteWritePreflight(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == PackageDryRunPreflightRequest.Tool => await RunOnStaAsync(run, total,
                () => ExecutePackageDryRunPreflight(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == PackageDryRunActRequest.Tool => await RunPackageDryRunAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool == ConfigurationSplitWriteRequest.Tool => await RunConfigurationSplitAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool == ConfigurationSplitRestoreRequest.Tool => await RunOnStaAsync(run, total,
                () => ExecuteConfigurationSplitRestore(run, findings, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool is ConfigurationSplitRestoreScope.Tool or ConfigurationSplitRecovery.Tool or
                ConfigurationSplitRecovery.InspectCompletedTool => await RunOnStaAsync(run, total,
                () => InspectOrRecoverConfigurationSplit(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool is StudyCapturePreflightRequest.Tool or StudyCaptureActRequest.Tool or
                StudyCaptureRecoveryRequest.Tool => await RunOnStaAsync(run, total,
                    () => ExecuteStudyCapture(run, total, findings, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool is StudyVariantRequest.Tool or StudyVariantRecoveryRequest.Tool => await RunOnStaAsync(run, total,
                () => ExecuteStudyVariant(run, total, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == WriteActRequest.Tool => await RunWriteActAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool == LivePartWriteScope.Tool => await RunOnStaAsync(run, total,
                () => ExecuteWritePreflight(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == LivePartWriteRequest.Tool => await RunLivePartWriteAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool == PairedStandaloneScope.Tool => await RunOnStaAsync(run, total,
                () => ExecuteWritePreflight(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == PairedStandaloneWriteRequest.Tool => await RunPairedStandaloneAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool == CreatedPartWriteScope.Tool => await RunOnStaAsync(run, total,
                () => ExecuteWritePreflight(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == CreatedPartWriteRequest.Tool => await RunCreatedPartWriteAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool == FirstSaveWriteScope.Tool => await RunOnStaAsync(run, total,
                () => ExecuteWritePreflight(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == FirstSaveWriteRequest.Tool => await RunFirstSaveWriteAsync(run, total, findings, cancel).ConfigureAwait(false),
            JobKind.Tool when run.Tool == WriteRestoreRequest.Tool => await RunOnStaAsync(run, total, () => ExecuteWriteRestore(run, findings, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == WriteRecoveryRequest.Tool => await RunOnStaAsync(run, total, () => ExecuteWriteRecovery(run, cancel)).ConfigureAwait(false),
            JobKind.Tool when run.Tool == WriteRecoveryRequest.RestorePreviewTool => await RunOnStaAsync(run, total,
                () => ExecuteWriteRecovery(run, cancel, preview: true)).ConfigureAwait(false),
            _ => await RunOnStaAsync(run, total, () => ExecuteTool(run, findings, cancel)).ConfigureAwait(false),
        };
        findings.AddRange(result.Findings ?? []); // what the STA wrapper itself found
        result = WithServerFault(result, findings, Volatile.Read(ref _faultsFailing) > 0, Volatile.Read(ref _faultsSeen) > 0);
        if (_documentClosed is not null && _closedUnder is { } under &&
            await services.Connection.LostWithinAsync(under, ExitWait).ConfigureAwait(false))
        {
            result = result with
            {
                Ok = false,
                Value = null,
                Truncated = false,
                FullResultPath = null,
                Error = new JobError(ErrorCode.SwLost, JobErrors.LostMessage) { Waivers = result.Error?.Waivers },
            };
            _documentClosed = null;
        }
        result = WithClosedDocument(result, findings, Volatile.Read(ref _documentClosed));
        return findings.Count > 0 ? result with { Findings = findings } : result;
    }

    /// <summary>
    /// Issue #12: a job that failed of a call SolidWorks failed inside (RPC_E_SERVERFAULT) but reported it under its own
    /// code (a write's preflight_failed or verify_failed; the bridge's change records depend on those codes, so they stay)
    /// gets a <see cref="JobFinding.ServerFault"/> finding: the bridge marks that SolidWorks as needing a restart, as
    /// <c>sw_faulted</c> does. A fault the job caught and carried on past (a best-effort probe, a cleanup) gets a
    /// <see cref="JobFinding.ServerFaultCaught"/> finding instead: a warning, not a restart.
    /// </summary>
    /// <param name="result">The job's result.</param>
    /// <param name="findings">The job's findings, added to.</param>
    /// <param name="failedOfFault">Whether a site that classified the job's failure saw a fault (<c>Lost</c>).</param>
    /// <param name="sawFault">Whether any COM check in the job's work saw one (<see cref="ComErrors.CountServerFaults"/>).</param>
    /// <returns>The result, unchanged.</returns>
    internal static ResultMessage WithServerFault(ResultMessage result, List<JobFinding> findings, bool failedOfFault, bool sawFault)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(findings);
        if (result.Error?.Code is ErrorCode.SwFaulted or ErrorCode.SwLost || findings.Exists(f => f.Kind is JobFinding.ServerFault or JobFinding.ServerFaultCaught))
            return result;
        if (failedOfFault && result.Error is not null)
            findings.Add(new JobFinding(JobFinding.ServerFault, "", JobErrors.ServerFaultMessage));
        else if (failedOfFault || sawFault)
            findings.Add(new JobFinding(JobFinding.ServerFaultCaught, "", JobErrors.ServerFaultCaughtMessage));
        return result;
    }

    /// <summary>
    /// A job under which a document was closed says so: before its error's message, and as a <c>documentClosed</c> finding.
    /// Nothing is added when SolidWorks was lost after all.
    /// </summary>
    internal static ResultMessage WithClosedDocument(ResultMessage result, List<JobFinding> findings, string? said)
    {
        if (said is null || result.Error?.Code == ErrorCode.SwLost)
            return result;
        findings.Add(new JobFinding("documentClosed", "", SnippetWireLimits.Clip(said, SnippetWireLimits.DetailLength)));
        return result.Error is { } error ? result with { Error = error with { Message = $"{said} {error.Message}" } } : result;
    }

    internal sealed record ClosedTarget(string Path, bool Open, bool Dirty, bool? Written);

    // Written: whether the target's file differs from what it was when the change started; null when that is not known.
    internal static string SayClosed(IReadOnlyList<ClosedTarget> targets)
    {
        // With every target still open, what was closed is not seen: it is the likeliest reading of the disconnect.
        var said = new List<string>
        {
            targets.Count != 0 && targets.All(target => target.Open)
                ? "Most likely a document was closed while SW-Agent was working on it."
                : JobErrors.DocumentClosedMessage,
        };
        foreach (var target in targets)
        {
            said.Add($"'{Path.GetFileName(target.Path)}' " + (target switch
            {
                { Open: true, Dirty: true } => "stays open, changed and unsaved.",
                { Open: true } => "stays open.",
                _ => "is no longer open: anything not saved when it closed is gone. " + target.Written switch
                {
                    true => "Its file was written since the change started, so it may have been saved with this edit in it: check it.",
                    false => "Its file has the size and write time it had when the change started, so nothing was saved to it.",
                    null => "Its file may have been saved with this edit in it, so check it.",
                },
            }));
        }
        return string.Join(" ", said);
    }

    // A file's size and write time, or null where they cannot be read.
    private static (long Length, DateTime Written)? StampOf(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.Length, file.LastWriteTimeUtc) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // What became of a write's targets, and where their earlier state is, after a document was closed under it.
    private string DescribeClosed(ISldWorks app, IReadOnlyList<string> targets, (long Length, DateTime Written)?[] before,
        string backup)
    {
        var said = JobErrors.DocumentClosedMessage;
        try
        {
            var states = new List<ClosedTarget>();
            for (var index = 0; index < targets.Count; index++)
            {
                var model = app.GetOpenDocumentByName(targets[index]) as ModelDoc2;
                try
                {
                    var now = StampOf(targets[index]);
                    states.Add(new(targets[index], model is not null, model?.GetSaveFlag() == true,
                        before[index] is { } then && now is { } at ? then != at : null));
                }
                finally { ComObjects.Release(model); }
            }
            said = SayClosed(states);
        }
#pragma warning disable CA1031 // Failing to look must not replace the job's failure.
        catch (Exception error)
#pragma warning restore CA1031
        {
            services.Log.Event("write.closedDocumentUnread", VerifiedReadFindings.Diagnosis(error));
            said += " Which documents are still open could not be read.";
        }
        return RetainedBackupFinding(backup) is null ? said : $"{said} '{backup}' holds what was kept of the earlier state.";
    }

    private Outcome ExecutePackageDryRunPreflight(RunMessage run, CancellationToken cancel)
    {
        JobMeasurements.SetRoute((run.Tool ?? "write") + "/preflight");
        using var phase = JobMeasurements.Phase("preflight");
        var clock = Stopwatch.StartNew();
        var instance = services.Connection.Instance;
        try
        {
            var request = PackageDryRunPreflightRequest.Parse(run.Payload);
            if (instance is null || request.Instance != new InstanceRef(instance.Pid, instance.Started))
                return Outcome.Failed(new JobError(ErrorCode.SwLost, "The bound SolidWorks instance is no longer attached."), clock.ElapsedMilliseconds);
            return new Outcome(PackageStepDryRun.Inspect(request, instance, services.DataRoot, cancel), null, clock.ElapsedMilliseconds, 0, null);
        }
        catch (WritePreflight.BusyException error)
        {
            return Outcome.Failed(JobError.From(ErrorCode.UserBusy, error), clock.ElapsedMilliseconds);
        }
        catch (Exception error) when (error is ArgumentException or JsonException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return Outcome.Failed(JobError.From(ErrorCode.PreflightFailed, error), clock.ElapsedMilliseconds);
        }
#pragma warning disable CA1031 // Route cancellation and COM failure through the worker's classifier.
        catch (Exception error)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, error);
            return Outcome.Failed(JobErrors.Classify(error, cancel.IsCancellationRequested, lost), clock.ElapsedMilliseconds,
                lost ? instance : null);
        }
    }

    private async Task<ResultMessage> RunPackageDryRunAsync(RunMessage run, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        PackageDryRunActRequest request;
        try { request = PackageDryRunActRequest.Parse(run.Payload); }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, error), new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
        }
        if (services.Queries is not { } queries || services.AcknowledgeWriteBoundary is null)
            return Failed(run, new JobError(ErrorCode.BridgeUnavailable, "The packaged dry-run executor is unavailable."),
                new JobTiming(0, 0, 0, total.ElapsedMilliseconds));

        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        try
        {
            using var compiled = await Task.Run(() => queries.GetOrCompileScript(request.Plan.Package.Code, cancel),
                CancellationToken.None).ConfigureAwait(false);
            if (!compiled.Succeeded)
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message),
                    new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
            return await RunOnStaAsync(run, total, () => ExecutePackageDryRun(run, request, compiled.Query, findings, cancel))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The packaged dry run was cancelled."),
                new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
        }
    }

    private async Task<ResultMessage> RunConfigurationSplitAsync(RunMessage run, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        ConfigurationSplitWriteRequest request;
        try { request = ConfigurationSplitWriteRequest.Parse(run.Payload); }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, error), new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
        }
        if (!services.ClosedRecipePorts || request.Plan.OpenMaster is not null && !services.OpenConfigurationSplits ||
            services.Queries is not { } queries || services.AcknowledgeWriteBoundary is null)
            return Failed(run, new JobError(ErrorCode.BridgeUnavailable, "The requested configuration split executor is unavailable."),
                new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        try
        {
            using var compiled = await Task.Run(() => queries.GetOrCompileScript(request.Plan.Package.Code!, cancel),
                CancellationToken.None).ConfigureAwait(false);
            if (!compiled.Succeeded)
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message),
                    new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
            return await RunOnStaAsync(run, total, () => ExecuteConfigurationSplit(run, request, compiled.Query, total, findings, cancel))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The configuration split was cancelled."),
                new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
        }
    }

    private Outcome ExecuteConfigurationSplit(RunMessage run, ConfigurationSplitWriteRequest request, CompiledQuery script, Stopwatch total,
        List<JobFinding> findings, CancellationToken cancel)
    {
        var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
            request.Plan.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
        return ExecuteControlledWrite(run, identity, (instance, boundary) =>
        {
            var app = (ISldWorks)instance.App;
            var caller = CallerContext.FromCallerInfo(run.Caller);
            var state = services.StateFor(instance);
            var hiddenHost = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
            var writableHost = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started, openPrivateWritable: true);
            var hidden = new HiddenDoc<ModelDoc2>(hiddenHost, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
            var writable = new HiddenDoc<ModelDoc2>(writableHost, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
            return request.Plan.OpenMaster is null ? Split() :
                LiveStepInputHold.Run(app, instance.Pid, request.Plan.Scope.Master, run,
                    TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed, services.Send, findings.Add,
                    Split, services.ReleaseInput, cancel);

            JsonObject Split() => ClosedSplitAct.Run(request, instance, services.DataRoot, caller, hidden, writable, boundary, (runtime, parameters) =>
            {
                var notices = new VerifiedReadFindings(path => path, publish: null);
                var context = new ScriptContext(app, parameters, dryRun: false, document: null,
                    new ScriptJobReporter(run.JobId, services.Log, services.Send, notices.Add, _ => { }),
                    value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                script.ExecuteScript(runtime, context);
                if (notices.Items.Any(notice => notice.Kind is "reportedWrite" or "scriptFailed"))
                    throw new IOException("The split script reported unexpected activity.");
            }, cancel);
        }, findings, cancel);
    }

    private Outcome ExecuteConfigurationSplitRestore(RunMessage run, List<JobFinding> findings, CancellationToken cancel)
    {
        ConfigurationSplitRestoreRequest request;
        try { request = ConfigurationSplitRestoreRequest.Parse(run.Payload); }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Outcome.Failed(JobError.From(ErrorCode.InvalidArgument, error), 0);
        }
        if (!services.ClosedRecipePorts || services.AcknowledgeWriteBoundary is null)
            return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The closed configuration restore executor is unavailable."), 0);
        var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
            request.Plan.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
        return ExecuteControlledWrite(run, identity, (instance, boundary) =>
            ClosedSplitRestore.Run(request, instance, services.DataRoot, boundary, cancel), findings, cancel);
    }

    private Outcome InspectOrRecoverConfigurationSplit(RunMessage run, CancellationToken cancel)
    {
        var instance = services.Connection.Instance;
        var timer = Stopwatch.StartNew();
        try
        {
            if (!services.ClosedRecipePorts || instance is null)
                return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The closed configuration split executor is unavailable."), 0);
            var report = run.Tool switch
            {
                ConfigurationSplitRecovery.Tool => ClosedSplitRestore.Recover(ConfigurationSplitRecovery.Parse(run.Payload), instance, services.DataRoot, cancel),
                ConfigurationSplitRecovery.InspectCompletedTool => ClosedSplitRestore.InspectCompleted(ConfigurationSplitRecovery.Parse(run.Payload),
                    instance, services.DataRoot, cancel),
                _ => ClosedSplitRestore.Inspect(ConfigurationSplitRestoreScope.Parse(run.Payload), instance, services.DataRoot, cancel),
            };
            return new Outcome(report, null, timer.ElapsedMilliseconds, 0, null);
        }
        catch (Exception error)
        {
            var lost = Lost(instance, error);
            return Outcome.Failed(JobErrors.Classify(error, cancel.IsCancellationRequested, lost), timer.ElapsedMilliseconds,
                lost ? instance : null);
        }
    }

    private Outcome ExecutePackageDryRun(RunMessage run, PackageDryRunActRequest request, CompiledQuery script,
        List<JobFinding> findings, CancellationToken cancel)
    {
        var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
            request.Plan.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
        return ExecuteControlledWrite(run, identity, (instance, boundary) =>
        {
            var app = (ISldWorks)instance.App;
            var caller = CallerContext.FromCallerInfo(run.Caller);
            var binding = request.Plan.Package;
            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sourceFolder"] = binding.Parameters.GetProperty("sourceFolder").GetString(),
                ["outputFolder"] = binding.Parameters.GetProperty("outputFolder").GetString(),
                ["recurse"] = binding.Parameters.GetProperty("recurse").GetBoolean(),
            };
            return PackageStepDryRun.Run(request, instance, services.DataRoot, boundary, recordProgress =>
            {
                var notices = new VerifiedReadFindings(path => path, publish: null);
                var context = new ScriptContext(app, new ScriptParams(parameters), binding.DryRun, document: null,
                    new ScriptJobReporter(run.JobId, services.Log, services.Send, notices.Add, recordProgress),
                    value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                try
                {
                    WaitForTestDelay(cancel);
                    script.ExecuteScript(new PackageDryRunRuntime(app, caller, cancel), context);
                    context.TryGetResult(out var value);
                    if (notices.Items.FirstOrDefault(notice => notice.Kind is "reportedWrite" or "scriptFailed") is { } unexpected)
                        throw new IOException($"The dry-run script reported unexpected activity at '{unexpected.Identity}': {unexpected.Evidence}");
                    return value;
                }
                finally
                {
                    findings.AddRange(notices.Items.Select(notice => new JobFinding(notice.Kind, notice.Identity, notice.Evidence)));
                }
            }, findings.Add, cancel);
        }, findings, cancel);
    }

    private sealed class PackageDryRunRuntime(ISldWorks app, CallerContext caller, CancellationToken cancel) : IKitRuntime
    {
        public ISldWorks App => app;
        public CallerContext Caller => caller;
        public CancellationToken Cancel => cancel;

        public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
            throw new InvalidOperationException("The packaged STEP dry run does not grant a document open.");
    }

    private async Task<ResultMessage> RunWriteActAsync(RunMessage run, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        WriteActRequest request;
        try { request = WriteActRequest.Parse(run.Payload); }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, error), new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
        }
        if ((request.Plan.NativeEdit?.UpgradeVersion == true && !services.ClosedPartUpgrades) ||
            services.Queries is not { } queries || services.AcknowledgeWriteBoundary is null)
            return Failed(run, new JobError(ErrorCode.BridgeUnavailable, "The controlled STEP executor is unavailable."),
                new JobTiming(0, 0, 0, total.ElapsedMilliseconds));

        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        try
        {
            using var compiled = await Task.Run(() => queries.GetOrCompileScript(request.Plan.Code, cancel),
                CancellationToken.None).ConfigureAwait(false);
            if (!compiled.Succeeded)
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message),
                    new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
            return await RunOnStaAsync(run, total, () => ExecuteWriteAct(run, request, compiled.Query, total, findings, cancel))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The requested export was cancelled."),
                new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
        }
    }

    private Outcome ExecuteWriteAct(RunMessage run, WriteActRequest request, CompiledQuery script, Stopwatch total,
        List<JobFinding> findings, CancellationToken cancel)
    {
        var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
            request.Plan.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
        return ExecuteControlledWrite(run, identity, (instance, boundary) =>
        {
            var app = (ISldWorks)instance.App;
            var state = services.StateFor(instance);
            var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
            var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                services.Log, services.Time, new HiddenDocOptions(
                    OnOpening: opening => services.Send(new PhaseMessage(run.JobId, opening ? JobPhase.OpeningDocument : JobPhase.Acting)),
                    OnFinding: findings.Add));
            var caller = CallerContext.FromCallerInfo(run.Caller);
            if (request.Plan.NativeEdit is not null)
                return ClosedPartEditAct.Run(request, instance, services.DataRoot, caller, hidden, state.Journal, boundary,
                    Execute, findings.Add, cancel);
            return request.Plan.LiveSourceToken is null ? Export() :
                LiveStepInputHold.Run(app, instance.Pid, request.Plan.Source, run, TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) -
                    total.Elapsed, services.Send, findings.Add, Export, services.ReleaseInput, cancel);

            JsonObject Export() => ClosedStepAct.Run(request, instance, services.DataRoot, caller, hidden, state.Journal,
                boundary, Execute, findings.Add, cancel);

            void Execute(IKitRuntime runtime, ScriptParams parameters)
            {
                WaitForTestDelay(cancel);
                var plan = request.Plan;
                var outputs = plan.NativeBatch?.ToDictionary(
                    file => Path.Combine(file.OutputFolder, file.FileName), file => file.ExistingOutput is not null, PathIdentity.Comparer)
                    ?? new Dictionary<string, bool>(PathIdentity.Comparer)
                    {
                        [Path.Combine(plan.OutputFolder, plan.FileName)] = plan.ExistingOutput is not null,
                    };
                var claims = new VerifiedReadFindings(path => path, publish: null);
                string? inconsistentClaim = null;
                var context = new ScriptContext(app, parameters, dryRun: false, document: null,
                    new ScriptJobReporter(run.JobId, services.Log, services.Send, ObserveClaim, distinguishFileClaims: true),
                    value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                try
                {
                    script.ExecuteScript(runtime, context);
                    if (inconsistentClaim is { } detail)
                        throw new IOException(detail);
                }
                finally
                {
                    findings.AddRange(claims.Items.Take(Math.Max(0, SnippetWireLimits.MaxFindings - findings.Count))
                        .Select(notice => new JobFinding(notice.Kind, notice.Identity, notice.Evidence)));
                }

                void ObserveClaim(VerifiedReadFinding notice)
                {
                    claims.Add(notice);
                    // A matching claim describes the required gate operation. The actor must still
                    // stage and verify that operation before publication and final success.
                    var claimPath = SnippetWireLimits.Clip(notice.Identity, SnippetWireLimits.PathLength);
                    var replaced = false;
                    var scoped = !string.IsNullOrWhiteSpace(notice.Identity) &&
                        outputs.TryGetValue(notice.Identity, out replaced);
                    var problem = notice.Kind switch
                    {
                        "scriptFailed" => $"The script reported a failure at '{claimPath}': " +
                            SnippetWireLimits.Clip(notice.Evidence, SnippetWireLimits.DetailLength),
                        "reportedWrite" when !scoped || replaced =>
                            $"The script claimed creation of '{claimPath}' outside its approved creation scope.",
                        "reportedModification" when !scoped || !replaced =>
                            $"The script claimed modification of '{claimPath}' outside its approved replacement scope.",
                        "scriptSkipped" when scoped => $"The script reported skipping the approved output '{claimPath}'.",
                        _ => null,
                    };
                    if (problem is not null)
                        Interlocked.CompareExchange(ref inconsistentClaim, problem, null);
                }
            }
        }, findings, cancel);
    }

    private async Task<ResultMessage> RunLivePartWriteAsync(RunMessage run, Stopwatch total, List<JobFinding> findings,
        CancellationToken cancel)
    {
        LivePartWriteRequest request;
        try { request = LivePartWriteRequest.Parse(run.Payload); }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, error), JobTiming.Zero);
        }
        if (!services.LivePartWrites || request.Plan.Scope.Edit.SaveToCurrentPath && !services.LivePartSaves ||
            request.Plan.LoadedParent is not null && !services.LoadedChildWrites ||
            request.Plan.Scope.OpenUpgrade is not null && !services.OpenPartVersionUpgrades ||
            services.Queries is not { } queries)
            return Failed(run, new JobError(ErrorCode.BridgeUnavailable, "The live part executor is unavailable."), JobTiming.Zero);

        var restoring = request.Plan.Scope.PriorChangeId is not null;
        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        try
        {
            using var compiled = restoring ? null : await Task.Run(
                () => queries.GetOrCompileScript(request.Plan.Scope.OpenUpgrade is not null ? OpenPartVersionUpgrade.Code :
                    request.Plan.Scope.Edit.SaveToCurrentPath ? LivePartDimensionEdit.SaveCode : LivePartDimensionEdit.Code, cancel), CancellationToken.None).ConfigureAwait(false);
            if (compiled is { Succeeded: false })
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message), JobTiming.Zero);
            return await RunOnStaAsync(run, total, () =>
            {
                var scope = request.Plan.Scope;
                var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
                    scope.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
                return ExecuteControlledWrite(run, identity, (instance, boundary) =>
                {
                    var app = (ISldWorks)instance.App;
                    var state = services.StateFor(instance);
                    var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                    var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                        services.Log, services.Time, new HiddenDocOptions(OnFinding: findings.Add));
                    var writableHost = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started, openPrivateWritable: true);
                    var writableHidden = new HiddenDoc<ModelDoc2>(writableHost, state.Journal, state.Leftovers, state.Unrestored,
                        services.Log, services.Time, new HiddenDocOptions(OnFinding: findings.Add));
                    var caller = CallerContext.FromCallerInfo(run.Caller);
                    services.Send(new PhaseMessage(run.JobId, JobPhase.BackingUp));
                    return LiveStepInputHold.Run(app, instance.Pid, request.Plan.LoadedParent?.Path ?? scope.Edit.Target, run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed, services.Send, findings.Add,
                        hold => request.Plan.LoadedParent is not null
                            ? LoadedChildWrite.Run(request, instance, services.DataRoot, caller, hidden, state.Journal,
                                boundary, Execute, findings.Add, LoadedChildCheckpoint,
                                () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel)
                            : LivePartWriteAct.Run(request, instance, services.DataRoot, caller, hidden, writableHidden, state.Journal,
                                boundary, Execute, findings.Add, RestoreFailed, () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);

                    void RestoreFailed(string detail)
                    {
                        services.Log.Event("liveRestore.failedBeforeCompensation", $"{request.ChangeId}: {detail}");
                        services.Send(new PhaseMessage(run.JobId, JobPhase.Compensating));
                    }

                    void LoadedChildCheckpoint(string point)
                    {
                        services.Log.Event("loadedChild.checkpoint", $"{request.ChangeId}: {point}");
                        if (services.TestDelayWork > TimeSpan.Zero &&
#if LOADED_CHILD_FORWARD_CANDIDATE
                            point == "child-release" &&
#endif
                            cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)))
                            cancel.ThrowIfCancellationRequested();
                    }

                    void Execute(IKitRuntime runtime, ScriptParams parameters)
                    {
                        WaitForTestDelay(cancel);
                        var context = new ScriptContext(app, parameters, dryRun: false, document: null,
                            new ScriptJobReporter(run.JobId, services.Log, services.Send,
                                claim => findings.Add(new JobFinding(claim.Kind, claim.Identity, claim.Evidence))),
                            value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                        compiled!.Query!.ExecuteScript(runtime, context);
                    }
                }, findings, cancel);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The live part operation was cancelled."), JobTiming.Zero);
        }
    }

    private async Task<ResultMessage> RunPairedStandaloneAsync(RunMessage run, Stopwatch total, List<JobFinding> findings,
        CancellationToken cancel)
    {
        PairedStandaloneWriteRequest request;
        try { request = PairedStandaloneWriteRequest.Parse(run.Payload); }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, error), JobTiming.Zero);
        }
        if (!services.PairedStandaloneWrites || services.Queries is not { } queries)
            return Failed(run, new JobError(ErrorCode.BridgeUnavailable, "The paired standalone executor is unavailable."), JobTiming.Zero);
        var restoring = request.Plan.Scope.PriorChangeId is not null;
        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        try
        {
            using var compiled = restoring ? null : await Task.Run(
                () => queries.GetOrCompileScript(PairedStandaloneEdit.Code, cancel), CancellationToken.None).ConfigureAwait(false);
            if (compiled is { Succeeded: false })
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message), JobTiming.Zero);
            return await RunOnStaAsync(run, total, () =>
            {
                var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
                    request.Plan.Scope.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
                return ExecuteControlledWrite(run, identity, (instance, boundary) =>
                {
                    var app = (ISldWorks)instance.App;
                    var state = services.StateFor(instance);
                    var caller = CallerContext.FromCallerInfo(run.Caller);
                    var readHost = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                    var writeHost = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started, openPrivateWritable: true);
                    var hidden = new HiddenDoc<ModelDoc2>(readHost, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
                    var rehearsal = new HiddenDoc<ModelDoc2>(writeHost, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
                    using var compensation = new CancellationTokenSource();
                    services.Send(new PhaseMessage(run.JobId, JobPhase.BackingUp));
                    return LiveStepInputHold.Run(app, instance.Pid, request.Plan.ActiveTarget, run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed, services.Send, findings.Add,
                        Apply, services.ReleaseInput, cancel);

                    JsonObject Apply()
                    {
                        PairedStandaloneObservation.RequireOwnership(request.Plan.Scope, instance, cancel);
                        var observation = PairedStandaloneObservation.Take(request.Plan, cancel);
                        JsonObject? result = null;
                        try
                        {
                            result = PairedStandaloneAct.Run(request, observation, services.DataRoot, caller, hidden,
                                rehearsal, state.Journal, boundary, restoring ? null : Execute, findings.Add,
                                AfterMember, StartCompensation, cancel, compensation.Token);
                            if (result["stage"]?.GetValue<string>() == "verified")
                            {
                                try { observation.Remember(request.ChangeId, cancel); }
                                catch (Exception error) when (PairedStandaloneRestore.IsObservedFailure(error))
                                {
                                    result["automaticUndo"] = false;
                                    findings.Add(new JobFinding("coverageLost", request.Plan.ActiveTarget,
                                        "The paired live results verified, but the worker could not retain uninterrupted undo observation."));
                                }
                            }
                            return result;
                        }
                        finally
                        {
                            try { observation.DisposeUnlessRetained(); }
                            catch (Exception error) when (result is not null && PairedStandaloneRestore.IsObservedFailure(error))
                            {
                                result["automaticUndo"] = false;
                                findings.Add(new JobFinding("coverageLost", request.Plan.ActiveTarget,
                                    "The worker could not fully release the paired model observation."));
                            }
                        }
                    }

                    void StartCompensation(string detail)
                    {
                        services.Log.Event("pairedStandalone.compensation", $"{request.ChangeId}: {detail}");
                        services.Send(new PhaseMessage(run.JobId, JobPhase.Compensating));
                        compensation.CancelAfter(TimeSpan.FromMinutes(2));
                    }

                    void AfterMember(int member)
                    {
#if HOLD_OFF_PROBE
                        PairedStandaloneProbe.FailAfterFirstMember(app, request, member);
#endif
                    }

                    void Execute(IKitRuntime runtime, ScriptParams parameters)
                    {
                        var context = new ScriptContext(app, parameters, dryRun: false, document: null,
                            new ScriptJobReporter(run.JobId, services.Log, services.Send,
                                claim => findings.Add(new JobFinding(claim.Kind, claim.Identity, claim.Evidence))),
                            value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                        compiled!.Query!.ExecuteScript(runtime, context);
                    }
                }, findings, cancel);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The paired standalone operation was cancelled."), JobTiming.Zero);
        }
    }

    private async Task<ResultMessage> RunCreatedPartWriteAsync(RunMessage run, Stopwatch total, List<JobFinding> findings,
        CancellationToken cancel)
    {
        CreatedPartWriteRequest request;
        try { request = CreatedPartWriteRequest.Parse(run.Payload); }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, error), JobTiming.Zero);
        }
        if (!CanCreate(request.Plan.Scope) || services.Queries is not { } queries)
            return Failed(run, new JobError(ErrorCode.BridgeUnavailable, $"The untitled {request.Plan.Scope.DocumentKind} executor is unavailable."), JobTiming.Zero);
        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        try
        {
            using var compiled = request.Plan.Scope.PriorChangeId is not null ? null : await Task.Run(
                () => queries.GetOrCompileScript(CreatedPartWriteScope.Code, cancel), CancellationToken.None).ConfigureAwait(false);
            if (compiled is { Succeeded: false })
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message), JobTiming.Zero);
            return await RunOnStaAsync(run, total, () =>
            {
                var scope = request.Plan.Scope;
                var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
                    scope.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
                return ExecuteControlledWrite(run, identity, (instance, boundary) =>
                {
                    var app = (ISldWorks)instance.App;
                    var caller = CallerContext.FromCallerInfo(run.Caller);
                    services.Send(new PhaseMessage(run.JobId, JobPhase.BackingUp));
                    return LiveStepInputHold.Run(app, instance.Pid, request.Plan.Title, run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed, services.Send, findings.Add,
                        hold => CreatedPartWrite.Run(request, instance, services.DataRoot, boundary, Execute,
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);

                    void Execute(ModelDoc2 model)
                    {
                        var context = new ScriptContext(app, new ScriptParams(new Dictionary<string, object?>(StringComparer.Ordinal)),
                            dryRun: false, document: model,
                            new ScriptJobReporter(run.JobId, services.Log, services.Send,
                                claim => findings.Add(new JobFinding(claim.Kind, claim.Identity, claim.Evidence))),
                            value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                        compiled!.Query!.ExecuteScript(new PackageDryRunRuntime(app, caller, cancel), context);
                        if (!context.TryGetResult(out var result) || result?.GetValue<bool>() != true)
                            throw new IOException("The checked snippet did not receive the created document.");
                    }
                }, findings, cancel);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The untitled creation or restore was cancelled."), JobTiming.Zero);
        }
    }

    private bool CanCreate(CreatedPartWriteScope scope) => scope.QualifiedAssembly ? services.QualifiedAssemblyWrites :
        scope.QualifiedPart ? services.QualifiedPartWrites :
        scope.QualifiedDrawing ? services.QualifiedDrawingWrites :
        scope.Kind is null ? services.CreatedPartWrites : services.CreatedDocumentTypeWrites;

    private async Task<ResultMessage> RunFirstSaveWriteAsync(RunMessage run, Stopwatch total, List<JobFinding> findings,
        CancellationToken cancel)
    {
        FirstSaveWriteRequest request;
        try { request = FirstSaveWriteRequest.Parse(run.Payload); }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, error), JobTiming.Zero);
        }
        if (!CanFirstSave(request.Plan.Scope) || services.Queries is not { } queries)
            return Failed(run, new JobError(ErrorCode.BridgeUnavailable, "The first-save executor is unavailable."), JobTiming.Zero);
        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        try
        {
            using var compiled = request.Plan.Scope.Direction != FirstSaveDirection.Save ? null : await Task.Run(
                () => queries.GetOrCompileScript(UntitledPartFirstSave.Code, cancel), CancellationToken.None).ConfigureAwait(false);
            if (compiled is { Succeeded: false })
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message), JobTiming.Zero);
            return await RunOnStaAsync(run, total, () =>
            {
                var scope = request.Plan.Scope;
                var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
                    scope.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
                return ExecuteControlledWrite(run, identity, (instance, boundary) =>
                {
                    var app = (ISldWorks)instance.App;
                    var caller = CallerContext.FromCallerInfo(run.Caller);
                    services.Send(new PhaseMessage(run.JobId, JobPhase.BackingUp));
                    return LiveStepInputHold.Run(app, instance.Pid, request.Plan.Title, run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - total.Elapsed, services.Send, findings.Add,
                        hold => CreatedPartWrite.RunFirstSave(request, instance, services.DataRoot, boundary, Execute, findings.Add,
                            services.FirstSaveResumes,
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);

                    void Execute(Action save)
                    {
                        var runtime = new FirstSavePartRuntime(app, caller, request.Plan.Title, scope.Edit.Destination, save, cancel);
                        var values = new ScriptParams(new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["untitledTitle"] = request.Plan.Title,
                            ["destination"] = scope.Edit.Destination,
                        });
                        var context = new ScriptContext(app, values, dryRun: false, document: null,
                            new ScriptJobReporter(run.JobId, services.Log, services.Send,
                                claim => findings.Add(new JobFinding(claim.Kind, claim.Identity, claim.Evidence))),
                            value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                        compiled!.Query!.ExecuteScript(runtime, context);
                        if (!runtime.Saved)
                            throw new IOException("The approved snippet did not invoke first save on the exact open part.");
                    }
                }, findings, cancel);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The first-save operation was cancelled."), JobTiming.Zero);
        }
    }

    // The Debug acceptance switch can hold an acknowledged act before it executes the script.
    private void WaitForTestDelay(CancellationToken cancel)
    {
        if (services.TestDelayWork > TimeSpan.Zero && cancel.WaitHandle.WaitOne(services.TestDelayWork))
            cancel.ThrowIfCancellationRequested();
    }

    private Outcome ExecuteWriteRestore(RunMessage run, List<JobFinding> findings, CancellationToken cancel)
    {
        WriteRestoreRequest request;
        try { request = WriteRestoreRequest.Parse(run.Payload); }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return Outcome.Failed(JobError.From(ErrorCode.InvalidArgument, error), 0);
        }
        var identity = new WriteBoundaryIdentity(run.JobId, request.ChangeId, request.OwnerSessionId,
            request.Plan.Instance, Guid.ParseExact(request.Nonce, "N"), request.PlanHash);
        return ExecuteControlledWrite(run, identity, (instance, boundary) =>
            request.Plan.LoadedAssembly is not null
                ? ExecuteLoadedAssemblyRestore(run, request, instance, boundary, findings, cancel)
                : request.Plan.NativeBatch is null
                ? StepRestoreAct.Run(request, instance, services.DataRoot, boundary, findings.Add, cancel)
                : ClosedFileSetRestore.Run(request, instance, services.DataRoot, boundary, cancel), findings, cancel);
    }

    private JsonObject ExecuteLoadedAssemblyRestore(RunMessage run, WriteRestoreRequest request, AttachedInstance instance,
        Action<ChangeBoundary> boundary, List<JobFinding> findings, CancellationToken cancel)
    {
        if (!services.LoadedAssemblyRestores)
            throw new IOException("The loaded assembly restore executor is unavailable.");
        var plan = request.Plan;
        var loaded = plan.LoadedAssembly!;
        using var approval = LoadedAssemblyRestoreEvidence.Take(plan);
        using var verification = ClosedStepAct.NewBackupDirectory(services.DataRoot, $"assembly-verify-{Guid.NewGuid():N}");
        var prior = new WriteRecoveryRequest(plan.PriorChangeId, plan.Instance, plan.OutputFolder, plan.OutputIdentity,
            plan.FileName, NativePart: true, NativeBatch: new(plan.NativeBatch!.PriorPlanHash,
                plan.NativeBatch.Files.Select(file => file.Scope).ToArray()), LoadedPrior: plan.LoadedPrior);
        var app = (ISldWorks)instance.App;
        var state = services.StateFor(instance);
        var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
        var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
            services.Log, services.Time, new HiddenDocOptions(OnFinding: findings.Add));
        services.Send(new PhaseMessage(run.JobId, JobPhase.BackingUp));
        return LiveStepInputHold.Run(app, instance.Pid, loaded.Path, run,
            TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs), services.Send, findings.Add,
            _ =>
            {
                var observer = new LiveAssemblyWriteScope(loaded.Path, plan.NativeBatch.Files[0].Scope.Destination,
                    plan.NativeBatch.Files[1].Scope.Destination, instance);
                observer.WithOwnedAssembly((parent, _, _) => { approval.Require(app, parent); return 0; },
                    cancel, allowReleased: plan.LoadedPrior?.Interrupted == true);
                var report = ClosedFileSetRestore.Inspect(prior, instance, services.DataRoot, cancel,
                    new(loaded.Path, verification, hidden, loaded.Token));
                var actual = StepRestoreInputs.Read(report["stepRestoreInputs"]!).Plan;
                if (actual.ComputeHash() != plan.ComputeHash() || report["nativeRestoreItems"] is not JsonArray items)
                    throw new IOException("The open assembly, both children or their selected archives changed since approval.");
                var archives = items.Select(item => item?["archive"]?.GetValue<string>() ??
                    throw new IOException("The retained component archive path is unavailable.")).ToArray();
                return LoadedAssemblyRestoreAct.Run(request, instance, services.DataRoot, archives,
                    hidden, boundary,
                    failure =>
                    {
                        services.Log.Event("loadedAssembly.restoreFailed", $"{request.ChangeId}: {failure}");
                        services.Send(new PhaseMessage(run.JobId, JobPhase.Compensating));
                    }, point =>
                    {
#if HOLD_OFF_PROBE
                        LiveAssemblyRestoreProbe.FailAtArmedCheckpoint(app, request, point);
                        if (point == "first-release" && LiveAssemblyRestoreProbe.InjectArmedMate(app, request, cancel))
                            services.Log.Event("loadedAssembly.injectedMate", request.ChangeId);
#endif
                        services.Log.Event("loadedAssembly.checkpoint", $"{request.ChangeId}: {point}");
                        if (services.TestDelayWork > TimeSpan.Zero &&
                            cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)))
                            cancel.ThrowIfCancellationRequested();
                    }, approval, cancel);
            }, services.ReleaseInput, cancel);
    }

    private Outcome ExecuteWriteRecovery(RunMessage run, CancellationToken cancel, bool preview = false)
    {
        var clock = Stopwatch.StartNew();
        var instance = services.Connection.Instance;
        try
        {
            var request = WriteRecoveryRequest.Parse(run.Payload);
            if (instance is null || request.Instance != new InstanceRef(instance.Pid, instance.Started))
                return Outcome.Failed(new JobError(ErrorCode.SwLost, "The recovery process is no longer attached."), 0);
            if (!preview && request.LoadedPrior is not null)
                throw new IOException("An interrupted loaded assembly restore requires a fresh approval.");
            var loadedParent = preview && services.LoadedAssemblyRestores && request.NativeBatch?.Files.Count == 2
                ? ClosedFileSetRestore.LoadedParent(request, instance, cancel)
                : null;
            if (loadedParent is not null)
            {
                var app = (ISldWorks)instance.App;
                var state = services.StateFor(instance);
                var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                    services.Log, services.Time);
                using var directory = ClosedStepAct.NewBackupDirectory(services.DataRoot, $"assembly-preview-{Guid.NewGuid():N}");
                var observed = ClosedFileSetRestore.Inspect(request, instance, services.DataRoot, cancel,
                    new(loadedParent, directory, hidden, Guid.NewGuid()));
                var plan = StepRestoreInputs.Read(observed["stepRestoreInputs"]!).Plan;
                LoadedAssemblyRestoreEvidence.Remember(plan, instance, cancel);
                return new Outcome(observed, null, clock.ElapsedMilliseconds, 0, null);
            }
            var report = request.NativeBatch is null
                ? preview ? StepRestorePreflight.Inspect(request, instance, services.DataRoot, cancel)
                    : StepRestoreAct.Recover(request, instance, services.DataRoot, cancel)
                : preview ? ClosedFileSetRestore.Inspect(request, instance, services.DataRoot, cancel)
                    : ClosedFileSetRestore.Recover(request, instance, services.DataRoot, cancel);
            return new Outcome(report,
                null, clock.ElapsedMilliseconds, 0, null);
        }
        catch (Exception error) when (error is IOException or ArgumentException or JsonException or UnauthorizedAccessException
            or InvalidOperationException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
        {
            var lost = Lost(instance, error);
            var diagnosis = preview && !lost && !cancel.IsCancellationRequested
                ? JobError.From(ErrorCode.PreflightFailed, error)
                : JobErrors.Classify(error, cancel.IsCancellationRequested, lost);
            return Outcome.Failed(diagnosis,
                clock.ElapsedMilliseconds, lost ? instance : null);
        }
    }

    private Outcome ExecuteControlledWrite(RunMessage run, WriteBoundaryIdentity identity,
        Func<AttachedInstance, Action<ChangeBoundary>, JsonObject> execute, List<JobFinding> findings, CancellationToken cancel,
        bool reportBackupDirectory = true, bool classifySaveSetFailure = false, IReadOnlyList<string>? targets = null)
    {
        var clock = Stopwatch.StartNew();
        var instance = services.Connection.Instance;
        if (instance is null || identity.Instance != new InstanceRef(instance.Pid, instance.Started))
            return Outcome.Failed(new JobError(ErrorCode.SwLost, "The approved SolidWorks process generation is no longer attached."), 0);
        if (services.AcknowledgeWriteBoundary is not { } acknowledge)
            return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The write boundary is unavailable."), 0);
        ChangeBoundary? entered = null;
        // Before the act, so that a target closed under it can be told saved from not.
        var stamps = (targets ?? []).Select(StampOf).ToArray();
        JobMeasurements.SetRoute(run.Tool ?? "write"); // a route that names itself has done so by now
        try
        {
            return new Outcome(execute(instance, next =>
            {
                var (from, to, token, phase) = next == ChangeBoundary.Acting ?
                    (WriteBoundaryStage.Backup, WriteBoundaryStage.Acting, cancel, JobPhase.Acting) :
                    (WriteBoundaryStage.Acting, WriteBoundaryStage.Verifying, CancellationToken.None, JobPhase.Verifying);
                if (next == ChangeBoundary.Verifying)
                    JobMeasurements.Region(null);
                using (JobMeasurements.Phase("boundary"))
                {
                    acknowledge(identity, from, to, token).GetAwaiter().GetResult();
                    entered = next;
                    services.Send(new PhaseMessage(run.JobId, phase));
                }
                // A cleanup runs no script, so its act has no region before or after one.
                if (next == ChangeBoundary.Acting && run.Tool != AgentDocumentTools.CleanupAct)
                    JobMeasurements.Region(JobMeasurements.BeforeSnippet);
            }), null, clock.ElapsedMilliseconds, 0, null);
        }
#pragma warning disable CA1031 // Uncertain act preserves its durable manifest for the bridge's recovery.
        catch (Exception error)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, error);
            if (error is CleanupBudgetStop stop && !lost && !cancel.IsCancellationRequested)
            {
                findings.Add(stop.Finding());
                return Outcome.Failed(new JobError(ErrorCode.VerifyIncomplete, stop.Message), clock.ElapsedMilliseconds);
            }
            if (error is CleanupStageInterrupted { InputWasReleased: true } interruptedInput && !lost)
                findings.Add(new JobFinding("ownedInputReleased", "", interruptedInput.Message));
            var backup = Path.Combine(services.DataRoot.BackupsDir, identity.ChangeId);
            if (!lost && _documentClosed is not null && instance.App is ISldWorks app)
            {
                _documentClosed = DescribeClosed(app, targets ?? [], stamps, backup);
                // A SolidWorks shutting down closes documents first: it is asked again after the look.
                if (!services.Connection.Answers(instance))
                {
                    lost = _lostAnswered = true;
                    _documentClosed = null;
                }
            }
            if (reportBackupDirectory && RetainedBackupFinding(backup) is { } retained)
                findings.Add(retained);
            services.Log.Event("write.failed", $"{identity.ChangeId}: {VerifiedReadFindings.Diagnosis(error)}");
#if DEBUG
            // Development builds keep where the failure came from; the message alone often names a Win32 status only.
            services.Log.Event("write.failed.at", error.ToString());
#endif
            if (error is StaleMeasurementException stale)
                findings.Add(stale.Finding("(write target)"));
            var diagnosis = ClassifyControlledWriteFailure(error, cancel.IsCancellationRequested, lost,
                entered, run.Tool, classifySaveSetFailure);
            return Outcome.Failed(diagnosis, clock.ElapsedMilliseconds, lost ? instance : null);
        }
    }

    // A change refused before its first backup leaves an empty folder, which retains nothing. This runs while another failure is
    // being reported, so a folder that cannot be read is reported as retained instead of replacing that failure.
    internal static JobFinding? RetainedBackupFinding(string backup)
    {
        using var phase = JobMeasurements.Phase("report");
        try
        {
            if (!Directory.Exists(backup) || !Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories).Any())
                return null;
        }
        catch (Exception unreadable) when (unreadable is IOException or UnauthorizedAccessException)
        {
            return new("backupRetained", backup, "The folder could not be read, so it is treated as retaining the work for this change.");
        }
        // The routes leave different manifests, so only a checkpoint folder is judged: one without its manifest is a capture that
        // ended before it was compared.
        var unvouched = Array.Empty<string>();
        try
        {
            unvouched = [.. Directory.EnumerateDirectories(backup, "checkpoint-*", SearchOption.AllDirectories)
                .Where(folder => !File.Exists(Path.Combine(folder, "checkpoint.json"))).Select(folder => Path.GetFileName(folder))];
        }
        catch (Exception unreadable) when (unreadable is IOException or UnauthorizedAccessException)
        {
        }
        return new("backupRetained", backup, "The folder and what it holds are retained for this change." + (unvouched.Length == 0 ? ""
            : $" {string.Join(", ", unvouched)} holds no checkpoint manifest, so it is not a verified backup."));
    }

    internal static JobError ClassifyControlledWriteFailure(Exception error, bool cancelled, bool lost,
        ChangeBoundary? entered, string? tool, bool classifySaveSetFailure)
    {
        var diagnosis = ClassifyFailure(error, cancelled, lost, entered, tool, classifySaveSetFailure);
        // SPEC/11 §6.4 item 6: what unsaved changes a failed assembly edit dropped goes with its failure, under the code it has anyway.
        for (Exception? carrier = error; carrier is not null; carrier = carrier.InnerException)
            if (carrier.Data[AgentWriteAct.DroppedChangesKey] is string dropped)
            {
                diagnosis = diagnosis with { Message = $"{diagnosis.Message} {dropped}" };
                break;
            }
        // SPEC/11 §2.3 item 4: the act waivers recorded before the failure (AgentWriteAct.Run) go with it on every classification.
        return diagnosis.Waivers is null && error.Data[SafetyRules.WaiversKey] is SafetyWaiver[] { Length: > 0 } waivers
            ? diagnosis with { Waivers = waivers } : diagnosis;
    }

    private static JobError ClassifyFailure(Exception error, bool cancelled, bool lost,
        ChangeBoundary? entered, string? tool, bool classifySaveSetFailure) =>
        error switch
        {
            CleanupStageInterrupted interrupted when !lost => interrupted.Error,
            // SPEC/11 §2.3 item 4: stopped before the first write, so the change was not confirmed rather than failed.
            WaiverFoundAtActException stop when !lost && !cancelled && entered is null => JobError.From(ErrorCode.NotConfirmed, stop),
            ExtensionExecutionException extension when !lost && !cancelled =>
                new JobError(ErrorCode.ExtensionFailed, extension.Message, extension.Result),
            WritePreflight.BusyException when !lost && !cancelled =>
                JobError.From(ErrorCode.UserBusy, error),
            SaveSetRefusedException refusal when !lost && !cancelled =>
                JobError.From(ErrorCode.SetRefused, refusal),
            _ when classifySaveSetFailure && JobErrors.ClassifyKnown(error, cancelled, lost) is { } known => known,
            LiveEditDiskVerification.ChangedException or AssemblyVerificationException when !lost && entered is not null =>
                JobError.From(ErrorCode.VerifyFailed, error),
            _ when !lost && entered == ChangeBoundary.Verifying && tool == PackageDryRunActRequest.Tool &&
                error is not OperationCanceledException => JobError.From(ErrorCode.VerifyFailed, error),
            _ when lost || cancelled || entered == ChangeBoundary.Acting =>
                JobErrors.Classify(error, cancelled, lost),
            _ => JobError.From(entered == ChangeBoundary.Verifying ? ErrorCode.VerifyFailed : ErrorCode.PreflightFailed, error),
        };

    private bool CanFirstSave(FirstSaveWriteScope scope) =>
        services.FirstSaveWrites && (!scope.Edit.Overwrite || services.FirstSaveOverwrites) &&
        (scope.Direction != FirstSaveDirection.ResumeUntitled || services.FirstSaveResumes);

    private Outcome ExecuteWritePreflight(RunMessage run, CancellationToken cancel)
    {
        JobMeasurements.SetRoute((run.Tool ?? "write") + "/preflight");
        using var phase = JobMeasurements.Phase("preflight");
        var clock = Stopwatch.StartNew();
        var instance = services.Connection.Instance;
        try
        {
            if (run.Tool == PairedStandaloneScope.Tool)
            {
                if (instance is null || !services.PairedStandaloneWrites)
                    return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The paired standalone executor is unavailable."), clock.ElapsedMilliseconds);
                var scope = PairedStandaloneScope.Parse(run.Payload);
                services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
                HiddenDoc<ModelDoc2>? recoveryReads = null;
                if (scope.InterruptedFirstMember == true)
                {
                    var state = services.StateFor(instance);
                    var host = new SldWorksHiddenDocHost((ISldWorks)instance.App, instance.Pid, instance.Started);
                    recoveryReads = new(host, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
                }
                return new Outcome(PairedStandalonePreflight.Inspect(scope, instance, services.DataRoot, services.Sta, recoveryReads, cancel), null,
                    clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Tool == FirstSaveWriteScope.Tool)
            {
                if (instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), clock.ElapsedMilliseconds);
                var scope = FirstSaveWriteScope.Parse(run.Payload);
                if (!CanFirstSave(scope))
                    return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The first-save executor is unavailable."), clock.ElapsedMilliseconds);
                services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
                return new Outcome(CreatedPartWrite.InspectFirstSave(scope, instance, services.DataRoot, cancel), null,
                    clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Tool == CreatedPartWriteScope.Tool)
            {
                if (instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), clock.ElapsedMilliseconds);
                var scope = CreatedPartWriteScope.Parse(run.Payload);
                if (!CanCreate(scope))
                    return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The untitled part executor is unavailable."), clock.ElapsedMilliseconds);
                services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
                HiddenDoc<ModelDoc2>? reads = null;
                if (scope.QualifiedTemplate && scope.PriorChangeId is null)
                {
                    var state = services.StateFor(instance);
                    var host = new SldWorksHiddenDocHost((ISldWorks)instance.App, instance.Pid, instance.Started);
                    reads = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
                }
                return new Outcome(CreatedPartWrite.Inspect(scope, instance, services.DataRoot, reads, cancel), null,
                    clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Tool == LivePartWriteScope.Tool)
            {
                if (instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), clock.ElapsedMilliseconds);
                if (!services.LivePartWrites)
                    return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The live part executor is unavailable."), clock.ElapsedMilliseconds);
                var scope = LivePartWriteScope.Parse(run.Payload);
                if ((scope.Edit.SaveToCurrentPath && !services.LivePartSaves) ||
                    (scope.OpenUpgrade is not null && !services.OpenPartVersionUpgrades))
                    return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The explicit open-part save is unavailable."), clock.ElapsedMilliseconds);
                services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
                if (scope.Instance != new InstanceRef(instance.Pid, instance.Started))
                    return Outcome.Failed(new JobError(ErrorCode.SwLost, "The bound SolidWorks instance is no longer attached."), clock.ElapsedMilliseconds);
                if (scope.PriorLoadedParent is not null && !services.LoadedChildWrites)
                    return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "Loaded-child restore is unavailable in this worker."), clock.ElapsedMilliseconds);
                var observed = services.LoadedChildWrites
                    ? LoadedChildWrite.Inspect(scope, instance, services.DataRoot, services.Sta, cancel) : null;
                observed ??= LivePartWritePreflight.Inspect(scope, instance, services.DataRoot, services.Sta, cancel);
                return new Outcome(observed, null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Tool == DocumentWriteInspection.Tool)
            {
                if (instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), clock.ElapsedMilliseconds);
                var inspection = DocumentWriteInspection.Parse(run.Payload);
                if (inspection.Instance != new InstanceRef(instance.Pid, instance.Started))
                    return Outcome.Failed(new JobError(ErrorCode.SwLost, "The bound SolidWorks instance is no longer attached."), clock.ElapsedMilliseconds);
                var refusal = DocumentWritePreflight.Inspect(inspection, instance, cancel);
                return Outcome.Failed(new JobError(refusal is null ? ErrorCode.InvalidArgument : ErrorCode.PreflightFailed,
                    refusal?.Message ?? inspection.ClosedProfileError ?? "The request is outside the supported document write profile.")
                    { RuleId = refusal?.RuleId }, clock.ElapsedMilliseconds);
            }
            if (run.Tool == OpenPartVersionUpgrade.RouteTool)
            {
                if (instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), clock.ElapsedMilliseconds);
                var target = UpgradeTargetInspection.Parse(run.Payload).Single();
                return new Outcome(OpenPartVersionRead.Route(target, instance, cancel), null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Tool == UpgradeTargetInspection.Tool)
            {
                if (instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), clock.ElapsedMilliseconds);
                WritePreflight.RequireUpgradeTargetsClosed(UpgradeTargetInspection.Parse(run.Payload), instance, cancel);
                return Outcome.Failed(new JobError(ErrorCode.InvalidArgument,
                    "The released upgrade-file-version script has no supported write executor."), clock.ElapsedMilliseconds);
            }
            if (run.Tool == ConfigurationSplitInspection.Tool)
            {
                if (!services.ClosedRecipePorts || instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The closed split candidate is unavailable."), clock.ElapsedMilliseconds);
                var split = ConfigurationSplitInspection.Parse(run.Payload);
                return new Outcome(ClosedPartConfigurationSplit.Inspect(split, instance, services.DataRoot.Root, cancel,
                    services.Sta, services.OpenConfigurationSplits), null,
                    clock.ElapsedMilliseconds, 0, null);
            }
            var request = WritePreflightRequest.Parse(run.Payload);
            if (request.NativeEdit?.UpgradeVersion == true && !services.ClosedPartUpgrades)
                return Outcome.Failed(new JobError(ErrorCode.BridgeUnavailable, "The closed recipe port is unavailable."), clock.ElapsedMilliseconds);
            if (instance is null || request.Instance != new InstanceRef(instance.Pid, instance.Started))
                return Outcome.Failed(new JobError(ErrorCode.SwLost, "The bound SolidWorks instance is no longer attached."), clock.ElapsedMilliseconds);
            var report = WritePreflight.Inspect(request, instance, services.DataRoot.Root, cancel);
            if (request.AllowLiveSource)
                LiveStepSource.ScheduleExpiry(services.Sta, report["closedStepInputs"]?["liveSourceToken"]?.GetValue<string>());
            return new Outcome(report, null, clock.ElapsedMilliseconds, 0, null);
        }
        catch (WritePreflight.BusyException error)
        {
            return Outcome.Failed(JobErrors.Classify(error, cancel.IsCancellationRequested, connectionLost: false), clock.ElapsedMilliseconds);
        }
        catch (Exception error) when (error is ArgumentException or JsonException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return Outcome.Failed(JobError.From(ErrorCode.PreflightFailed, error), clock.ElapsedMilliseconds);
        }
#pragma warning disable CA1031 // The preflight reports COM failure and cancellation using the job's normal classifier.
        catch (Exception error)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, error);
            return Outcome.Failed(JobErrors.Classify(error, cancel.IsCancellationRequested, lost), clock.ElapsedMilliseconds, lost ? instance : null);
        }
    }

    private async Task<ResultMessage> RunOnStaAsync(RunMessage run, Stopwatch total, Func<Outcome> execute, long compileMs = 0)
    {
        services.Send(new PhaseMessage(run.JobId, JobPhase.Running));
        var outcome = await OnStaAsync(run, execute).ConfigureAwait(false);
        ReportLost(outcome);
        if (outcome.Error is { } error)
            return WithNotes(FailedOnSta(run, outcome, error, compileMs, total.ElapsedMilliseconds), outcome);

        services.Send(new PhaseMessage(run.JobId, JobPhase.Serialising));
        var serialise = Stopwatch.StartNew();
        var full = (JsonObject)outcome.Value!;
        var shaped = ResultShaper.Shape(full);
        string? fullPath = null;
        int? rawCharacters = null;
        if (shaped.Truncated)
        {
            var fullText = full.ToJsonString(ResultJson.Options);
            rawCharacters = fullText.Length;
            fullPath = await WriteFullResultAsync(run, fullText).ConfigureAwait(false);
        }
        var value = ToElement(shaped.Value);
        var timing = outcome.Timing(compileMs, serialise.ElapsedMilliseconds, total.ElapsedMilliseconds);
        services.Log.Event("job.done", $"{run.JobId} {run.Tool ?? run.Kind.ToString()} run={outcome.RunMs}ms total={timing.TotalMs}ms truncated={shaped.Truncated}");
        return WithNotes(
            ResultMessage.Success(run.JobId, value, timing, fullPath) with { OriginalResultCharacters = rawCharacters }, outcome);
    }

    private static ResultMessage WithNotes(ResultMessage result, Outcome outcome)
    {
        List<JobFinding> notes = [.. outcome.OptionNotes ?? []];
        if (outcome.CommandFlag is { } flag)
            notes.Insert(0, flag);
        return notes.Count == 0 ? result : result with { Findings = notes };
    }

#if HOLD_OFF_PROBE
    private static string? PrivateWriteProbeCode(JsonElement payload)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("what", out var what) &&
            what.ValueKind == JsonValueKind.String && what.GetString() == "closedStepProbe" &&
            payload.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
        {
            if (args.TryGetProperty("neutralImportTransaction", out _))
                return PackagedFileProvenance.ImportPartSourceCode;
            if (WriteRecipeProbe.Read(args) is { } recipe)
                return recipe.Code;
            if (args.TryGetProperty("package", out var package) && package.ValueKind == JsonValueKind.Object &&
                args.EnumerateObject().Count() == 2)
            {
                if (args.TryGetProperty("ap214Transaction", out var ap) && ap.ValueKind == JsonValueKind.True)
                    return PackagedFileProvenance.PreferenceSourceCode;
                if (args.TryGetProperty("nativePartTransaction", out var native) && native.ValueKind == JsonValueKind.True)
                    return PackagedFileProvenance.NativeDimensionSourceCode;
                if (args.TryGetProperty("renameTransaction", out var rename) && rename.ValueKind == JsonValueKind.True)
                    return PackagedFileProvenance.RenameSourceCode;
                if (args.TryGetProperty("groupTransaction", out var group) && group.ValueKind == JsonValueKind.True)
                    return PackagedFileProvenance.GroupSourceCode;
            }
            if (args.TryGetProperty("nativePartTransaction", out var mode) && mode.ValueKind == JsonValueKind.True &&
                args.EnumerateObject().Count() == 1)
                return ClosedPartEdit.Code;
            if (args.TryGetProperty("nativeBatchTransaction", out var batch) && batch.ValueKind == JsonValueKind.True &&
                args.EnumerateObject().Count() == 1)
                return ClosedPartGateBatchProbe.Code;
            if (args.TryGetProperty("nativeBatchRecoveryPrepare", out var recovery) && recovery.ValueKind == JsonValueKind.True &&
                args.EnumerateObject().Count() == 1)
                return ClosedPartGateBatchProbe.Code;
        }
        return null;
    }

    private async Task<ResultMessage> RunPrivateWriteProbeAsync(RunMessage run, Stopwatch total, string code, CancellationToken cancel)
    {
        if (services.Queries is not { } queries)
            return Failed(run, new JobError(ErrorCode.BridgeUnavailable, "The test script compiler is unavailable."), JobTiming.Zero);
        try
        {
            using var compiled = await Task.Run(() => queries.GetOrCompileScript(code, cancel),
                CancellationToken.None).ConfigureAwait(false);
            if (!compiled.Succeeded)
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message), JobTiming.Zero);
            return await RunOnStaAsync(run, total, () => ExecuteTest(run, cancel, compiled.Query)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, "The private write probe was cancelled."), JobTiming.Zero);
        }
    }
#endif

    // On the STA thread. Never throws: every failure becomes the job's error.
    private Outcome ExecuteTest(RunMessage run, CancellationToken cancel
#if HOLD_OFF_PROBE
        , CompiledQuery? probeScript = null
#endif
        )
    {
        var clock = Stopwatch.StartNew();
        if (services.Connection.Instance is not { } instance)
            return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), 0);
        try
        {
#if DEBUG
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var baseline) &&
                baseline.ValueKind == JsonValueKind.String && baseline.GetString() == AssemblyReadBaselineJob.Name)
            {
                if (services.DataRoot.Instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.InvalidArgument, "The assembly baseline requires a named test instance."), 0);
                var evidence = AssemblyReadBaselineJob.Run(instance, run.Payload.GetProperty("args"), cancel);
                return new Outcome(evidence, null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var tree) &&
                tree.ValueKind == JsonValueKind.String && tree.GetString() == TreeReadProbeJob.Name)
            {
                if (services.DataRoot.Instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.InvalidArgument, "The tree comparison requires a named test instance."), 0);
                var compared = TreeReadProbeJob.Run((ISldWorks)instance.App, cancel);
                return new Outcome(compared, null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var readers) &&
                readers.ValueKind == JsonValueKind.String && readers.GetString() == CheapReadsJob.Name)
            {
                if (services.DataRoot.Instance is null)
                    return Outcome.Failed(new JobError(ErrorCode.InvalidArgument, "The reader comparison requires a named test instance."), 0);
                using var job = JobCommandScope.Begin(services.SettingsFor(instance), services.StateFor(instance).Journal,
                    CommandInProgressMode.Reads);
                var compared = CheapReadsJob.Run((ISldWorks)instance.App, cancel);
                return new Outcome(compared, null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var verify) &&
                verify.ValueKind == JsonValueKind.String && verify.GetString() == "verifiedReadProbe")
            {
                var app = (ISldWorks)instance.App;
                var caller = CallerContext.FromCallerInfo(run.Caller);
                var executor = new Verification.VerifiedReadExecutor(app, caller, cancel);
                var result = VerifiedReadProbeJob.Run(executor, app, run.Payload.GetProperty("args"), cancel);
                if (result.Error is { } error)
                {
                    var details = string.Join(" ", result.Findings.Select(finding => $"{finding.Identity}: {finding.Evidence}"));
                    return Outcome.Failed(new JobError(error, details), clock.ElapsedMilliseconds);
                }
                return new Outcome(result.ToJson(), null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var probe) && probe.ValueKind == JsonValueKind.String && probe.GetString() == "uiOwnershipProbe")
            {
                var sample = UiOwnershipProbeJob.Run((ISldWorks)instance.App, run.Payload.GetProperty("args"));
                return new Outcome(sample, null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var measurement) &&
                measurement.ValueKind == JsonValueKind.String && measurement.GetString() == "measurementFixture")
            {
                var sample = MeasurementFixtureJob.Run((ISldWorks)instance.App, run.Payload.GetProperty("args"));
                return new Outcome(sample, null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var phaseEFixture) &&
                phaseEFixture.ValueKind == JsonValueKind.String && phaseEFixture.GetString() == AgentAcceptanceFixture.Job)
            {
                if (services.DataRoot.Instance is not { } fixtureInstance)
                    return Outcome.Failed(new JobError(ErrorCode.InvalidArgument,
                        "Phase E fixture work requires a named test instance."), clock.ElapsedMilliseconds);
                if (!run.Payload.TryGetProperty("args", out var fixtureArgs) || fixtureArgs.ValueKind != JsonValueKind.Object ||
                    !fixtureArgs.TryGetProperty("action", out var fixtureAction) || fixtureAction.ValueKind != JsonValueKind.String)
                    return Outcome.Failed(new JobError(ErrorCode.InvalidArgument,
                        "Phase E fixture work requires an args object with a string action."), clock.ElapsedMilliseconds);
                var action = fixtureAction.GetString()!;
                if (action == OwnedStopNativeReadback.Action)
                {
                    var native = OwnedStopNativeReadback.Run(services.DataRoot, new(instance.Pid, instance.Started), fixtureArgs);
                    return new Outcome(native, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (fixtureAction.GetString() is ReleasedBevelFixture.EditAction or ReleasedBevelFixture.ObserveAction)
                {
                    var evidence = ReleasedBevelFixture.Run(instance, services.DataRoot, services.AgentWriteGeneration,
                        fixtureArgs, cancel);
                    return new Outcome(evidence, null, clock.ElapsedMilliseconds, 0, null);
                }
                var sample = AgentAcceptanceFixture.Run(instance, services.StateFor(instance), CreateAgentCheckpointReader(instance), fixtureInstance,
                    fixtureArgs, (source, act) => LiveStepInputHold.Run((ISldWorks)instance.App, instance.Pid,
                        source, run, TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - clock.Elapsed, services.Send, _ => { },
                        act, services.ReleaseInput, cancel), cancel);
                return new Outcome(sample, null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var timing) &&
                timing.ValueKind == JsonValueKind.String && timing.GetString() == "assemblyTiming")
            {
                var sample = AssemblyTimingJob.Run((ISldWorks)instance.App, run.Payload.GetProperty("args"), cancel);
                return new Outcome(sample, null, clock.ElapsedMilliseconds, 0, null);
            }
#if HOLD_OFF_PROBE
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var variant) &&
                variant.ValueKind == JsonValueKind.String && variant.GetString() == StudyVariantProbe.Job)
            {
                if (!services.Slot.IsTest)
                    return Outcome.Failed(new JobError(ErrorCode.InvalidArgument, "The study probe requires a dedicated test worker."), 0);
                var evidence = StudyVariantProbe.Run((ISldWorks)instance.App, run.Payload.GetProperty("args"), cancel);
                if (evidence.ContainsKey("stepPath"))
                    evidence["bridgeJobId"] = run.JobId.Value;
                return new Outcome(evidence, null, clock.ElapsedMilliseconds, 0, null);
            }
#endif
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var what) &&
                what.ValueKind == JsonValueKind.String && what.GetString() == "undoProbe")
            {
#if HOLD_OFF_PROBE
                var rehearsalArgs = run.Payload.GetProperty("args");
                var rehearsalAction = rehearsalArgs.TryGetProperty("action", out var rehearsalName) &&
                    rehearsalName.ValueKind == JsonValueKind.String ? rehearsalName.GetString() : null;
                if (rehearsalAction == "finishOpenStepRecovery")
                {
                    var arguments = new Payload(rehearsalArgs, rehearsalAction);
                    _ = arguments.RequiredString("action");
                    var proof = arguments.RequiredString("proof");
                    arguments.RejectUnknown();
                    var data = OpenStepRecoveryProbe.Finish((ISldWorks)instance.App, proof, cancel);
                    return new Outcome(data, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (rehearsalAction == "inspectStudyCaptureCandidate")
                {
                    var arguments = new Payload(rehearsalArgs, rehearsalAction);
                    _ = arguments.RequiredString("action");
                    var source = arguments.RequiredString("source");
                    var runFolder = arguments.RequiredString("runFolder");
                    arguments.RejectUnknown();
                    var observed = StudyCaptureEligibility.Inspect(instance, source, runFolder, cancel);
                    return new Outcome(observed, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (rehearsalAction == "captureStudyFixture")
                {
                    var arguments = new Payload(rehearsalArgs, rehearsalAction);
                    _ = arguments.RequiredString("action");
                    var pid = arguments.RequiredInt("pid", 1, int.MaxValue);
                    var takeover = arguments.OptionalBool("takeover", false);
                    var retain = arguments.OptionalBool("retain", false);
                    arguments.RejectUnknown();
                    if (takeover && retain)
                        throw new ArgumentException("Retain applies only to the positive study capture case.");
                    var app = (ISldWorks)instance.App;
                    var generation = FixtureGeneration.Read(app);
                    if (generation.Pid != pid || app.GetDocumentCount() != 0)
                        throw new IOException("Study capture requires the exact empty disposable SolidWorks process.");
                    var data = LiveStepInputHold.Run(app, instance.Pid, "Disposable study assembly", run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - clock.Elapsed, services.Send, _ => { },
                        hold => LiveAssemblyRestoreProbe.RunStudyCapture(app, generation,
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested,
                            takeover ? () => hold.Release("release-input") : null, retain, cancel), services.ReleaseInput, cancel);
                    return new Outcome(data, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (rehearsalAction is "editRetainedStudyFixture" or "releaseStudyFixture" or "inspectPublicStudyCaptureFiles")
                {
                    var arguments = new Payload(rehearsalArgs, rehearsalAction);
                    _ = arguments.RequiredString("action");
                    var manifest = arguments.RequiredString("manifest");
                    var inspect = rehearsalAction == "inspectPublicStudyCaptureFiles"
                        ? PublicStudyCaptureProbe.Parse(arguments.RequiredString("publicCapture")) : null;
                    var sha = inspect is null ? arguments.OptionalString("captureSha256") : arguments.RequiredString("captureSha256");
                    arguments.RejectUnknown();
                    var app = (ISldWorks)instance.App;
                    var data = LiveAssemblyRestoreProbe.ContinueRetainedStudy(app, FixtureGeneration.Read(app), manifest,
                        edit: rehearsalAction == "editRetainedStudyFixture", sha, cancel, inspect);
                    return new Outcome(data, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (rehearsalAction == "archiveRetainedPairedFailure")
                {
                    var app = (ISldWorks)instance.App;
                    var state = services.StateFor(instance);
                    var archiveHost = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                    var privateHost = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started, openPrivateWritable: true);
                    var archive = new HiddenDoc<ModelDoc2>(archiveHost, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
                    var writable = new HiddenDoc<ModelDoc2>(privateHost, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
                    var retained = LiveStepInputHold.Run(app, instance.Pid, "Retain the exact disposable partial pair", run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - clock.Elapsed, services.Send, _ => { },
                        hold => PairedStandaloneRetainedProbe.Run(instance, services.DataRoot, rehearsalArgs, archive, writable,
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel), services.ReleaseInput, cancel);
                    return new Outcome(retained, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (rehearsalAction == "armPairedStandaloneAfterFirst")
                {
                    var arguments = new Payload(rehearsalArgs, rehearsalAction);
                    _ = arguments.RequiredString("action");
                    var folder = Guid.ParseExact(arguments.RequiredString("folder"), "N");
                    var hardLoss = arguments.OptionalBool("hardLoss", false);
                    arguments.RejectUnknown();
                    var armed = PairedStandaloneProbe.ArmFirstMemberFailure((ISldWorks)instance.App, folder, hardLoss, cancel);
                    return new Outcome(armed, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (rehearsalAction == "rehearsePairedStandaloneReload")
                {
                    var arguments = new Payload(rehearsalArgs, rehearsalAction);
                    _ = arguments.RequiredString("action");
                    var folder = Guid.ParseExact(arguments.RequiredString("folder"), "N");
                    var stopAfterFirst = arguments.OptionalBool("stopAfterFirst", false);
                    arguments.RejectUnknown();
                    var app = (ISldWorks)instance.App;
                    var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                    var state = services.StateFor(instance);
                    var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                        services.Log, services.Time);
                    var result = LiveStepInputHold.Run(app, instance.Pid, "Disposable standalone pair", run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - clock.Elapsed, services.Send, _ => { },
                        hold => PairedStandaloneProbe.RehearseReload(app, folder, stopAfterFirst, hidden, state.Journal,
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);
                    return new Outcome(result, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (rehearsalAction is "addClearPublicBatchChildProperty" or "observeClearPublicBatchChildProperty" or
                    "removeClearPublicBatchChildProperty")
                {
                    var arguments = new Payload(rehearsalArgs, rehearsalAction);
                    _ = arguments.RequiredString("action");
                    arguments.RejectUnknown();
                    var host = new SldWorksHiddenDocHost((ISldWorks)instance.App, instance.Pid, instance.Started);
                    var state = services.StateFor(instance);
                    var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                        services.Log, services.Time);
                    var app = (ISldWorks)instance.App;
                    var observed = LiveStepInputHold.Run(app, instance.Pid, "Disposable clear-flag metadata fixture", run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - clock.Elapsed, services.Send, _ => { },
                        hold => LiveAssemblyRestoreProbe.MeasureClearChildProperty(instance, services.DataRoot,
                            rehearsalAction, hidden, () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);
                    return new Outcome(observed, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (rehearsalAction == "rehearseCleanParentRestore")
                {
                    var host = new SldWorksHiddenDocHost((ISldWorks)instance.App, instance.Pid, instance.Started);
                    var state = services.StateFor(instance);
                    var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                        services.Log, services.Time);
                    var observed = LiveAssemblyRestoreProbe.RehearseCleanParent(instance, services.DataRoot, rehearsalArgs, hidden, cancel);
                    return new Outcome(observed, null, clock.ElapsedMilliseconds, 0, null);
                }
#if LOADED_CHILD_WRITE_CANDIDATE
                if (rehearsalAction == "measureInterruptedForward")
                {
                    var host = new SldWorksHiddenDocHost((ISldWorks)instance.App, instance.Pid, instance.Started);
                    var state = services.StateFor(instance);
                    var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                        services.Log, services.Time);
                    var app = (ISldWorks)instance.App;
                    var observed = LiveStepInputHold.Run(app, instance.Pid, "Stopped loaded-child fixture", run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - clock.Elapsed, services.Send, _ => { },
                        hold => LiveAssemblyRestoreProbe.MeasureInterruptedForward(instance, services.DataRoot, rehearsalArgs, hidden, state.Journal,
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);
                    return new Outcome(observed, null, clock.ElapsedMilliseconds, 0, null);
                }
#endif
                if (rehearsalAction is "rehearseLoadedForward" or "rehearseLoadedForwardInverse" or
                    "markPublicLoadedChildParentDirty" or "observePublicLoadedChild" or "sealPublicLoadedChildCleanup")
                {
                    var arguments = new Payload(rehearsalArgs, "rehearseLoadedForward");
                    _ = arguments.RequiredString("action");
                    arguments.RejectUnknown();
                    var app = (ISldWorks)instance.App;
                    var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                    var state = services.StateFor(instance);
                    var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                        services.Log, services.Time);
                    var data = LiveStepInputHold.Run(app, instance.Pid, LiveAssemblyRestoreProbe.LoadedForwardParent(instance), run,
                        TimeSpan.FromSeconds(90), services.Send, _ => { },
                        hold => rehearsalAction is "rehearseLoadedForward" or "rehearseLoadedForwardInverse"
                            ? LiveAssemblyRestoreProbe.RehearseLoadedForward(instance, services.DataRoot, hidden, state.Journal,
                                () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested,
                                rehearsalAction == "rehearseLoadedForwardInverse", cancel)
                            : LiveAssemblyRestoreProbe.SamplePublicLoadedChild(instance, services.DataRoot, hidden, rehearsalAction,
                                () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);
                    return new Outcome(data, null, clock.ElapsedMilliseconds, 0, null);
                }
#endif
#if HOLD_OFF_PROBE && LIVE_PART_WRITE_CANDIDATE
                var args = run.Payload.GetProperty("args");
                if (args.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String &&
                    action.GetString() is "closeRetainedLiveWritePair" or "closeInterruptedLiveEdit")
                {
                    var app = (ISldWorks)instance.App;
                    if (action.GetString() == "closeInterruptedLiveEdit")
                    {
                        var cleanup = LiveStepInputHold.Run(app, instance.Pid, "Close unchanged interrupted test fixture", run,
                            TimeSpan.FromSeconds(45), services.Send, _ => { },
                            hold => UndoProbeJob.CloseUnchangedInterruptedEdit(app, services.DataRoot, args,
                                () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                            services.ReleaseInput, cancel);
                        return new Outcome(cleanup, null, clock.ElapsedMilliseconds, 0, null);
                    }
                    var state = services.StateFor(instance);
                    var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                    var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                        services.Log, services.Time);
                    var closed = LiveStepInputHold.Run(app, instance.Pid, "Close verified disposable fixture", run,
                        TimeSpan.FromSeconds(45), services.Send, _ => { },
                        hold => UndoProbeJob.CloseRetainedLiveWritePair(instance, services.DataRoot, args, hidden,
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);
                    return new Outcome(closed, null, clock.ElapsedMilliseconds, 0, null);
                }
#endif
                var sample = UndoProbeJob.Run((ISldWorks)instance.App, services.DataRoot, run.Payload.GetProperty("args"),
                    run, services.Send, services.ReleaseInput, cancel);
                return new Outcome(sample, null, clock.ElapsedMilliseconds, 0, null);
            }
#if HOLD_OFF_PROBE
#if CLOSED_RECIPE_PORT_CANDIDATE
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var recipePort) &&
                recipePort.ValueKind == JsonValueKind.String && recipePort.GetString() == "closedRecipePortProbe")
            {
                var app = (ISldWorks)instance.App;
                var state = services.StateFor(instance);
                var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                var writableHost = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started, openPrivateWritable: true);
                var readOnly = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
                var writable = new HiddenDoc<ModelDoc2>(writableHost, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
                var args = run.Payload.GetProperty("args");
                var action = args.GetProperty("action").GetString();
                if (action == "verifyRetainedSplitArchives")
                {
                    var retained = ClosedRecipePortProbe.VerifyRetainedSplitArchives(app, services.DataRoot, args, readOnly, cancel);
                    return new Outcome(retained, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (action is "probeOpenSplit" or "prepareSimpleSplit")
                {
                    var result = LiveStepInputHold.Run(app, instance.Pid, "Disposable open configuration split", run,
                        TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs) - clock.Elapsed, services.Send, _ => { },
                        hold =>
                        {
                            bool Holding() => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested;
                            return action == "prepareSimpleSplit"
                                ? ClosedRecipePortProbe.PrepareSplit(app, args, writable, Holding, cancel)
                                : ClosedRecipePortProbe.ProbeOpenSplit(app, args, readOnly, writable, Holding, cancel);
                        },
                        services.ReleaseInput, cancel);
                    return new Outcome(result, null, clock.ElapsedMilliseconds, 0, null);
                }
                var recipeFixture = ClosedRecipePortProbe.Run(app, args, readOnly, writable, cancel);
                return new Outcome(recipeFixture, null, clock.ElapsedMilliseconds, 0, null);
            }
#endif
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var creation) &&
                creation.ValueKind == JsonValueKind.String && creation.GetString() == "createdPartProbe")
            {
#if CREATED_PART_WRITE_CANDIDATE
#if FIRST_SAVE_OVERWRITE_CANDIDATE
                if (run.Payload.GetProperty("args").TryGetProperty("armFirstSaveFault", out _))
                {
                    var fault = CreatedPartWrite.ArmFirstSaveFault(instance, run.Payload.GetProperty("args"), cancel);
                    return new Outcome(fault, null, clock.ElapsedMilliseconds, 0, null);
                }
#endif
                if (run.Payload.GetProperty("args").TryGetProperty("sampleCreatedType", out _))
                {
                    var args = run.Payload.GetProperty("args");
                    var sampleType = args.TryGetProperty("fixtureAction", out _)
                        ? LiveStepInputHold.Run((ISldWorks)instance.App, instance.Pid, "Untitled type fixture", run,
                            TimeSpan.FromSeconds(25), services.Send, _ => { },
                            hold => CreatedPartWrite.ReadCreatedTypeFixture(instance, services.DataRoot, args,
                                () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                            services.ReleaseInput, cancel)
                        : CreatedPartWrite.ReadCreatedTypeFixture(instance, services.DataRoot, args, () => false, cancel);
                    return new Outcome(sampleType, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (run.Payload.GetProperty("args").TryGetProperty("newDocumentType", out _))
                {
                    var app = (ISldWorks)instance.App;
                    var state = services.StateFor(instance);
                    var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                    var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored, services.Log, services.Time);
                    var proof = LiveStepInputHold.Run((ISldWorks)instance.App, instance.Pid, "Untitled template fixture", run,
                        TimeSpan.FromSeconds(55), services.Send, _ => { },
                        hold => CreatedPartWrite.ProbeDocumentType((ISldWorks)instance.App, services.DataRoot, run.Payload.GetProperty("args"),
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, hidden, cancel),
                        services.ReleaseInput, cancel);
                    return new Outcome(proof, null, clock.ElapsedMilliseconds, 0, null);
                }
#if FIRST_SAVE_WRITE_CANDIDATE
                if (run.Payload.GetProperty("args").TryGetProperty("firstSaveTitleCollision", out _))
                {
                    var evidence = LiveStepInputHold.Run((ISldWorks)instance.App, instance.Pid, "First-save title collision fixture", run,
                        TimeSpan.FromSeconds(35), services.Send, _ => { },
                        hold => CreatedPartWrite.ReadFirstSaveTitleCollision(instance, services.DataRoot, run.Payload.GetProperty("args"),
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);
                    return new Outcome(evidence, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (run.Payload.GetProperty("args").TryGetProperty("firstSavePublicFixture", out _))
                {
                    var fixture = CreatedPartWrite.FirstSavePublicFixture(instance, services.DataRoot, run.Payload.GetProperty("args"), cancel);
                    return new Outcome(fixture, null, clock.ElapsedMilliseconds, 0, null);
                }
#endif
                if (run.Payload.GetProperty("args").TryGetProperty("firstSaveCleanup", out _))
                {
                    var closed = LiveStepInputHold.Run((ISldWorks)instance.App, instance.Pid, "Clean first-save fixture", run,
                        TimeSpan.FromSeconds(30), services.Send, _ => { },
                        hold => CreatedPartWrite.CloseFirstSaveControl(instance, run.Payload.GetProperty("args"),
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);
                    return new Outcome(closed, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (run.Payload.GetProperty("args").TryGetProperty("firstSave", out _))
                {
                    var proof = LiveStepInputHold.Run((ISldWorks)instance.App, instance.Pid, "Untitled first-save fixture", run,
                        TimeSpan.FromSeconds(60), services.Send, _ => { },
                        hold => CreatedPartWrite.FirstSaveProbe(instance, run.Payload.GetProperty("args"),
                            () => hold.IsHolding && !services.ReleaseInput.IsCancellationRequested, cancel),
                        services.ReleaseInput, cancel);
                    return new Outcome(proof, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (run.Payload.GetProperty("args").TryGetProperty("knownBystander", out var bystander))
                {
                    var evidence = CreatedPartWrite.Bystander(instance, bystander.GetString()!, cancel);
                    return new Outcome(evidence, null, clock.ElapsedMilliseconds, 0, null);
                }
                if (run.Payload.GetProperty("args").TryGetProperty("fixture", out _))
                {
                    var fixture = CreatedPartWrite.Fixture(instance, run.Payload.GetProperty("args"), cancel);
                    return new Outcome(fixture, null, clock.ElapsedMilliseconds, 0, null);
                }
#endif
                var sample = CreatedPartProbe.Run((ISldWorks)instance.App, run.Payload.GetProperty("args"), cancel);
                return new Outcome(sample, null, clock.ElapsedMilliseconds, 0, null);
            }
            if (run.Payload.ValueKind == JsonValueKind.Object && run.Payload.TryGetProperty("what", out var step) &&
                step.ValueKind == JsonValueKind.String && step.GetString() == "closedStepProbe")
            {
                var app = (ISldWorks)instance.App;
                var state = services.StateFor(instance);
                var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
                var findings = new List<JobFinding>();
                var hidden = new HiddenDoc<ModelDoc2>(host, state.Journal, state.Leftovers, state.Unrestored,
                    services.Log, services.Time, new HiddenDocOptions(OnFinding: findings.Add));
                var args = run.Payload.GetProperty("args");
                JsonObject result;
                if (args.TryGetProperty("nativeBatchRecovery", out var resume) && resume.ValueKind == JsonValueKind.True)
                    result = ClosedPartGateBatchProbe.Resume(instance, services.DataRoot, args, cancel);
                else if (probeScript is not null)
                {
                    var caller = CallerContext.FromCallerInfo(run.Caller);
                    var package = args.TryGetProperty("package", out var payload)
                        ? payload.Deserialize<PackagedFileProvenance>(JsonSerializerOptions.Web)
                            ?? throw new ArgumentException("The test package binding is required.")
                        : null;
                    var recipe = WriteRecipeProbe.Read(args);
                    var recovery = args.TryGetProperty("nativeBatchRecoveryPrepare", out _);
                    if (args.TryGetProperty("neutralImportTransaction", out var neutral))
                        result = NeutralImportGateProbe.Run(instance, hidden, services.DataRoot, state.Journal, caller, neutral,
                            package ?? throw new ArgumentException("A reviewable package binding is required."), Execute, findings.Add, cancel);
                    else if (recovery || args.TryGetProperty("nativeBatchTransaction", out _))
                        result = ClosedPartGateBatchProbe.Run(instance, host, hidden, state.Journal, caller, Execute, findings.Add, cancel,
                            recovery ? services.DataRoot : null);
                    else
                        result = recipe is { Edit: null } || args.TryGetProperty("ap214Transaction", out _)
                            ? Ap214GateProbe.Run(instance, host, hidden, state.Journal, caller, package, Execute, findings.Add, cancel)
                            : NativePartGateProbe.Run(instance, host, hidden, state.Journal, caller, Execute, findings.Add, cancel, package, recipe?.Edit);

                    void Execute(IKitRuntime runtime, ScriptParams parameters)
                    {
                        var context = new ScriptContext(app, parameters, dryRun: false, document: null,
                            new ScriptJobReporter(run.JobId, services.Log, services.Send, _ => { }),
                            value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                        probeScript.ExecuteScript(runtime, context);
                    }
                }
                else
                    result = ClosedStepProbe.Run(app, host, hidden, args,
                        new LiveStepGateProbe(instance, hidden, state.Journal, CallerContext.FromCallerInfo(run.Caller), findings.Add, cancel), cancel);
                result["HiddenOpenFindings"] = JsonSerializer.SerializeToNode(findings);
                return new Outcome(result, null, clock.ElapsedMilliseconds, 0, null);
            }
#endif
#endif
            var value = TestJobs.Run(run.Payload, services.SettingsFor(instance), services.StateFor(instance).Journal, cancel);
            return new Outcome(value, null, clock.ElapsedMilliseconds, 0, null);
        }
#pragma warning disable CA1031 // Every failure of the test job is the job's result, classified as a tool's.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, ex);
            services.Log.Event("job.exception", $"{run.JobId} {ex.GetType().FullName} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
            return Outcome.Failed(JobErrors.Classify(ex, cancel.IsCancellationRequested, lost), clock.ElapsedMilliseconds, lost ? instance : null);
        }
    }

    private async Task<ResultMessage> RunCompiledAsync(RunMessage run, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        var isScript = run.Kind == JobKind.Snippet;
        VerifiedScriptRequest? request = null;
        string code;
        string? observeDocument = null;
        try
        {
            if (isScript)
                request = VerifiedScriptRequest.Parse(run.Payload, run.Caller);
            if (request is null)
                (code, observeDocument) = QueryArguments(run.Payload);
            else
                code = request.Code;
        }
        catch (ArgumentException ex)
        {
            return Failed(run, JobError.From(ErrorCode.InvalidArgument, ex), new JobTiming(0, 0, 0, total.ElapsedMilliseconds));
        }
        if (request is { Extension: { } extension })
            return await RunVerifiedExtensionAsync(run, request, extension, total, findings, cancel).ConfigureAwait(false);

        var subject = request?.PackageVersion is not null ? "packaged script" : isScript ? "snippet" : "query";
        if (services.Queries is not { } queries)
            return Failed(run, new JobError(ErrorCode.QueryFailed, "This worker has no query compiler."), new JobTiming(0, 0, 0, total.ElapsedMilliseconds));

        services.Send(new PhaseMessage(run.JobId, JobPhase.Compiling));
        var compileClock = Stopwatch.StartNew();
        QueryCompileResult compiled;
        try
        {
            // Off the STA thread, on the thread pool: QueryCompiler.Compile refuses an STA caller.
            compiled = await Task.Run(() => isScript ? queries.GetOrCompileScript(code, cancel) :
                queries.GetOrCompile(code, cancel), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return Failed(run, new JobError(ErrorCode.Cancelled, $"The {subject} was cancelled while it compiled."), new JobTiming(compileClock.ElapsedMilliseconds, 0, 0, total.ElapsedMilliseconds));
        }
        catch (ObjectDisposedException)
        {
            return Failed(run, new JobError(ErrorCode.SwNotRunning, "The worker is shutting down."), new JobTiming(compileClock.ElapsedMilliseconds, 0, 0, total.ElapsedMilliseconds));
        }
        var compileMs = compileClock.ElapsedMilliseconds;

        Outcome outcome;
        using (compiled)
        {
            if (!compiled.Succeeded)
                return Failed(run, new JobError(compiled.Error.Code, compiled.Error.Message), new JobTiming(compileMs, 0, 0, total.ElapsedMilliseconds));
            services.Log.Event(request?.PackageVersion is not null ? "script.compiled" : $"{subject}.compiled", $"{run.JobId} {(compiled.FromCache ? "cached" : "compiled")} in {compileMs} ms{(compiled.ServerElapsed is { } server ? $" (server {server.TotalMilliseconds:0} ms)" : "")}");
            if (cancel.IsCancellationRequested)
                return Failed(run, new JobError(ErrorCode.Cancelled, $"The {subject} was cancelled before it ran."), new JobTiming(compileMs, 0, 0, total.ElapsedMilliseconds));

            if (request is not null && UncheckedDocumentAccess.Find(request.Code) is { Length: > 0 } reach)
                services.Log.Event("script.documentReach", $"{run.JobId} {UncheckedDocumentAccess.LogLine(reach)}");
            if (!isScript)
                services.Send(new PhaseMessage(run.JobId, JobPhase.Running));
            var query = compiled.Query;
            outcome = await OnStaAsync(run, () => request is null ? ExecuteQuery(run, query, observeDocument, findings, cancel) :
                request.Verification == ReadVerification.Verified ? ExecuteVerifiedScript(run, request, query.ExecuteScript, findings, cancel) :
                ExecuteObservedScript(run, request, query.ExecuteScript, findings, cancel)).ConfigureAwait(false);
        }
        if (isScript)
            return CompleteVerifiedRead(run, outcome, subject, compileMs, total);
        ReportLost(outcome);
        if (outcome.Error is { } error)
            return FailedOnSta(run, outcome, error, compileMs, total.ElapsedMilliseconds);

        var timing = outcome.Timing(compileMs, outcome.SerialiseMs, total.ElapsedMilliseconds);
        var shaped = ResultShaper.ShapeQuery(outcome.Value);
        string? fullPath = null;
        int? rawCharacters = null;
        if (shaped.Truncated)
        {
            var fullText = ToText(WithObservation(outcome.Value));
            rawCharacters = fullText.Length;
            fullPath = await WriteFullResultAsync(run, fullText).ConfigureAwait(false);
        }
        services.Log.Event("job.done", $"{run.JobId} {subject} compile={compileMs}ms run={outcome.RunMs}ms serialise={outcome.SerialiseMs}ms total={timing.TotalMs}ms truncated={shaped.Truncated}");
        return ResultMessage.Success(run.JobId, ToElement(WithObservation(shaped.Value)), timing, fullPath) with { OriginalResultCharacters = rawCharacters };

        JsonNode? WithObservation(JsonNode? value) => outcome.Measurement is null ? value :
            new JsonObject { ["result"] = value, ["observation"] = outcome.Measurement.ToJson() };
    }

    private async Task<ResultMessage> RunVerifiedExtensionAsync(RunMessage run, VerifiedScriptRequest request,
        ExtensionInvocation extension, Stopwatch total, List<JobFinding> findings, CancellationToken cancel)
    {
        if (services.Slot != SlotId.User)
            return Failed(run, new JobError(ErrorCode.InvalidArgument, "Extension jobs run only on the user slot."), JobTiming.Zero);
        services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
        Dictionary<string, string> files;
        try
        {
            files = await Task.Run(() => WorkerLibraryFiles.Resolve(extension), cancel).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException or BadImageFormatException)
        {
            return Failed(run, new JobError(cancel.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.PreflightFailed,
                $"Extension '{extension.Id}', entry '{extension.Entry}': {error.Message}"), JobTiming.Zero);
        }
        var resolveMs = total.ElapsedMilliseconds;
        services.Log.Event("extension.resolved", $"{run.JobId} {extension.Id}:{extension.Entry} {resolveMs} ms");
        var outcome = await OnStaAsync(run, () => RefuseExtensionThatOpens(run, extension, files, cancel) ??
            ExecuteVerifiedScript(run, request,
                (runtime, context) => ExtensionJobRunner.Execute(extension, files, runtime, context,
                    milliseconds => services.Log.Event("extension.entryReady", $"{run.JobId} {extension.Id}:{extension.Entry} {milliseconds} ms"),
                    services.ExtensionJobStarted),
                findings, cancel)).ConfigureAwait(false);
        return CompleteVerifiedRead(run, outcome, $"extension {extension.Id}:{extension.Entry}", resolveMs, total);
    }

    // SPEC/11 §4.1: where the open notice cannot be heard, code that can open a file is not run verified. Null to run the read.
    private Outcome? RefuseExtensionThatOpens(RunMessage run, ExtensionInvocation extension, Dictionary<string, string> files,
        CancellationToken cancel)
    {
        var instance = services.Connection.Instance;
        if (instance is null)
            return null;
        try
        {
            // Asks SolidWorks for its revision, so SolidWorks can be found gone here.
            if (SolidWorksEvents.ApplicationSinkAllowed((ISldWorks)instance.App))
                return null;
            var opens = ExtensionOpenScan.Find(extension.WorkerDirectory, files.Values);
            return opens.Length == 0 ? null : Outcome.Failed(
                new JobError(ErrorCode.PreflightFailed, UncheckedDocumentAccess.ExtensionRefusal(opens))
                {
                    RuleId = SafetyRules.ScopeReadExtensionOpen,
                }, 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException)
        {
            return Outcome.Failed(new JobError(ErrorCode.PreflightFailed,
                $"Extension '{extension.Id}', entry '{extension.Entry}': {error.Message}"), 0);
        }
#pragma warning disable CA1031 // Errors from the job's COM connection become its result, as in ExecuteVerifiedScript.
        catch (Exception error)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, error);
            services.Log.Event("job.exception", $"{run.JobId} {error.GetType().FullName} {ComErrors.Hex(error.HResult)}: {error.Message}");
            return Outcome.Failed(JobErrors.Classify(error, cancel.IsCancellationRequested, lost), 0, lost ? instance : null);
        }
    }

    private ResultMessage CompleteVerifiedRead(RunMessage run, Outcome outcome, string subject, long preparationMs, Stopwatch total)
    {
        ReportLost(outcome);
        if (outcome.Error is { } error)
            return FailedOnSta(run, outcome, error, preparationMs, total.ElapsedMilliseconds);
        // The bounded JSON travels to the bridge so it can cap the final envelope and findings together.
        var timing = outcome.Timing(preparationMs, outcome.SerialiseMs, total.ElapsedMilliseconds);
        services.Log.Event("job.done", $"{run.JobId} {subject} prepare={preparationMs}ms run={outcome.RunMs}ms total={timing.TotalMs}ms" +
            (outcome.Waivers is null ? "" : " observed"));
        return ResultMessage.Success(run.JobId, ToElement(outcome.Value), timing) with { Waivers = outcome.Waivers };
    }

    // The script and its verification run synchronously on the worker STA.
    private Outcome ExecuteVerifiedScript(RunMessage run, VerifiedScriptRequest request, Action<IKitRuntime, ScriptContext> execute,
        List<JobFinding> findings, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        var instance = services.Connection.Instance;
        if (instance is null)
            return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), 0);
        var verifying = false;
        JobError? callbackFailure = null;
        services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
        // SPEC/11 §6.1 item 8. Extension reads carry no source here, so this sees snippets and packaged scripts.
        if (UncheckedDocumentAccess.Find(request.Code) is { Length: > 0 } reach)
        {
            return Outcome.Failed(new JobError(ErrorCode.PreflightFailed, UncheckedDocumentAccess.Refusal(reach))
            {
                RuleId = SafetyRules.ProofReadUncheckedDocument,
            }, clock.ElapsedMilliseconds);
        }
        try
        {
            var caller = CallerContext.FromCallerInfo(run.Caller);
            var app = (ISldWorks)instance.App;
            var executor = new VerifiedReadExecutor(app, caller, cancel);
            services.Log.Event("script.purpose", $"{run.JobId} {request.Purpose}");
            var outcome = executor.Execute(request.Targets, scope =>
            {
                var parameters = new Dictionary<string, object?>(request.Parameters, StringComparer.Ordinal)
                {
                    [request.TargetParameter] = request.SingleTarget ? scope.Targets.Keys.Single() : Array.AsReadOnly(scope.Targets.Keys.ToArray()),
                };
                // With one declared target, ctx.Document is the verified model itself, so a script has no reason to ask for the active one.
                var declared = request.Extension is null && scope.Targets.Count == 1 ? scope.Targets.Values.Single() : null;
                var context = new ScriptContext(app, new ScriptParams(parameters), request.DryRun, declared,
                    new ScriptJobReporter(run.JobId, services.Log, services.Send, scope.ReportFinding),
                    value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                using var runtime = new VerifiedScriptRuntime(app, instance.Pid, caller, scope, scope.ReportFinding, cancel);
                execute(runtime, context);
                context.TryGetResult(out var value);
                return value;
            }, () => services.Send(new PhaseMessage(run.JobId, JobPhase.Acting)), error =>
            {
                verifying = true;
                if (error is not null)
                    callbackFailure = CallbackError(error, Gone(instance, error), cancel);
                services.Send(new PhaseMessage(run.JobId, JobPhase.Verifying, callbackFailure));
            }, RecordFinding, request.OpenTargets);
            verifying = false;
            if (outcome.Error is { } error)
            {
                var known = error switch
                {
                    ErrorCode.QueryFailed => callbackFailure,
                    ErrorCode.PreflightFailed when outcome.Cause is { } cause =>
                        JobErrors.ClassifyKnown(cause, cancel.IsCancellationRequested, Gone(instance, cause)),
                    _ => null,
                };
                return Outcome.Failed(known ?? new JobError(error, VerifiedReadMessage(error, outcome.Findings))
                {
                    RuleId = error switch
                    {
                        ErrorCode.PreflightFailed => SafetyRules.RuleOf(outcome.Cause),
                        ErrorCode.VerifyFailed => VerifiedReadFindings.RuleOf(outcome.Findings),
                        _ => null,
                    },
                }, clock.ElapsedMilliseconds);
            }

            services.Send(new PhaseMessage(run.JobId, JobPhase.Serialising));
            return new(outcome.Value, null, clock.ElapsedMilliseconds, 0, null);
        }
#pragma warning disable CA1031 // Errors from the job's COM connection and execution become its result.
        catch (Exception error)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, error);
            services.Log.Event("job.exception", $"{run.JobId} {error.GetType().FullName} {ComErrors.Hex(error.HResult)}: {VerifiedReadFindings.Diagnosis(error)}");
            var diagnosis = JobErrors.Classify(error, cancel.IsCancellationRequested, lost);
            if (verifying)
            {
                RecordFinding(new(lost ? "connectionLost" : "comparisonInterrupted", "(session)", VerifiedReadFindings.Diagnosis(error)));
                diagnosis = callbackFailure ??
                    new(ErrorCode.VerifyIncomplete, "The script returned, but final verification was interrupted.");
            }
            return Outcome.Failed(diagnosis, clock.ElapsedMilliseconds, lost ? instance : null);
        }

        void RecordFinding(VerifiedReadFinding finding)
        {
            var row = new JobFinding(finding.Kind, finding.Identity, finding.Evidence);
            if (findings.Contains(row))
                return;
            findings.Add(row);
            services.Send(new FindingMessage(run.JobId, row));
        }
    }

    // SPEC/11 §6.1: the observed read, on the worker STA. verification "auto" (sent only in Auto mode) runs the verified read when no
    // target needs observing. Never throws: every failure becomes the job's error, carrying the observed-read waiver.
    private Outcome ExecuteObservedScript(RunMessage run, VerifiedScriptRequest request, Action<IKitRuntime, ScriptContext> execute,
        List<JobFinding> findings, CancellationToken jobCancel)
    {
        var clock = Stopwatch.StartNew();
        // SPEC/11 §6.1 item 4: the script is stopped before the bridge's deadline kill, so the after snapshot and the restore of the
        // session's preferences still run when a read reaches its deadline.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(jobCancel);
        stop.CancelAfter(ObservedReadExecutor.StopAfter(TimeSpan.FromMilliseconds(run.Deadlines.ComputeMs)));
        var cancel = stop.Token;
        var instance = services.Connection.Instance;
        if (instance is null)
            return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), 0);
        services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting));
        CallerContext caller;
        try { caller = CallerContext.FromCallerInfo(run.Caller); }
        catch (ArgumentException ex) { return Outcome.Failed(JobError.From(ErrorCode.InvalidArgument, ex), 0); }
        var runtime = Runtime(run, instance, caller, findings, cancel);
        // From here on a failure is an observed read's, and says so even when the executor never got to answer.
        var observing = false;
        try
        {
            var app = (ISldWorks)instance.App;
            var executor = new ObservedReadExecutor(runtime,
                () => new SldWorksHiddenDocHost(app, instance.Pid, instance.Started).ReferencedByVisibleDocuments(null, assemblyComponentsOnly: true),
                RecordFinding);
            if (!UncheckedDocumentAccess.Observes(request.Verification, request.Code, () => executor.ShouldObserve(request.Targets)))
            {
                services.Log.Event("script.verification", $"{run.JobId} auto: verified");
                stop.CancelAfter(Timeout.InfiniteTimeSpan);
                return ExecuteVerifiedScript(run, request, execute, findings, jobCancel);
            }
            services.Log.Event("script.verification", $"{run.JobId} {request.Verification.ToWire()}: observed");
            observing = true;
            services.Send(new PhaseMessage(run.JobId, JobPhase.Preflighting) { Observed = true });
            services.Log.Event("script.purpose", $"{run.JobId} {request.Purpose}");
            // SPEC/11 §6.1 item 8: in Auto the agent did not choose this, so the result says why and how to verify.
            if (request.Verification == ReadVerification.Auto && UncheckedDocumentAccess.Find(request.Code) is { Length: > 0 } reach)
                RecordFinding(new(UncheckedDocumentAccess.AutoNoteKind, "(session)", UncheckedDocumentAccess.AutoNote(reach)));
            var outcome = executor.Execute(request.Targets, scoped =>
            {
                var parameters = new Dictionary<string, object?>(request.Parameters, StringComparer.Ordinal)
                {
                    [request.TargetParameter] = request.SingleTarget ? request.Targets.Single() : Array.AsReadOnly(request.Targets.ToArray()),
                };
                var declared = ObservedReadExecutor.DeclaredDocument(app, request.Targets, caller);
                try
                {
                    var context = new ScriptContext(app, new ScriptParams(parameters), request.DryRun, declared,
                        new ScriptJobReporter(run.JobId, services.Log, services.Send, finding => RecordFinding(new(finding.Kind, finding.Identity, finding.Evidence))),
                        value => QueryResultWalker.CaptureScriptResult(value, caller, cancel), cancel);
                    execute(scoped, context);
                    context.TryGetResult(out var value);
                    return value;
                }
                finally { ComObjects.Release(declared); }
            }, () => services.Send(new PhaseMessage(run.JobId, JobPhase.Acting)),
                error => services.Send(new PhaseMessage(run.JobId, JobPhase.Verifying,
                    error is null ? null : JobErrors.ClassifyKnown(error, cancel.IsCancellationRequested, false) ??
                        new JobError(ErrorCode.QueryFailed, VerifiedReadFindings.Diagnosis(error)))));
            services.Log.Event("observed.stages", $"{run.JobId} before={outcome.Stages.Before}ms run={outcome.Stages.Run}ms after={outcome.Stages.After}ms");
            if (outcome.Error is { Code: ErrorCode.Cancelled } && stop.IsCancellationRequested && !jobCancel.IsCancellationRequested)
            {
                return Outcome.Failed(new JobError(ErrorCode.Timeout, "The observed read reached its deadline. SW-Agent stopped the script, " +
                    "compared the open documents and restored the session's preferences; see the findings.") { Waivers = [outcome.Waiver] }, clock.ElapsedMilliseconds);
            }
            if (outcome.Error is { } failure)
                return Outcome.Failed(failure, clock.ElapsedMilliseconds);
            services.Send(new PhaseMessage(run.JobId, JobPhase.Serialising));
            return new(outcome.Value, null, clock.ElapsedMilliseconds, 0, null) { Waivers = [outcome.Waiver] };
        }
#pragma warning disable CA1031 // Errors from the job's COM connection and execution become its result.
        catch (Exception error)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, error) || StampLost(instance, runtime);
            services.Log.Event("job.exception", $"{run.JobId} {error.GetType().FullName} {ComErrors.Hex(error.HResult)}: {VerifiedReadFindings.Diagnosis(error)}");
            var failure = JobErrors.Classify(error, cancel.IsCancellationRequested, lost);
            return Outcome.Failed(observing ? failure with { Waivers = [ObservedReadExecutor.Waiver(request.Targets)] } : failure,
                clock.ElapsedMilliseconds, lost ? instance : null);
        }

        void RecordFinding(JobFinding finding)
        {
            var row = finding with
            {
                Path = SnippetWireLimits.Clip(finding.Path, SnippetWireLimits.PathLength),
                Detail = SnippetWireLimits.Clip(finding.Detail, SnippetWireLimits.DetailLength),
            };
            if (findings.Contains(row) || findings.Count >= SnippetWireLimits.MaxFindings)
                return;
            findings.Add(row);
            services.Send(new FindingMessage(run.JobId, row));
        }
    }

    private static JobError CallbackError(Exception error, bool lost, CancellationToken cancel)
    {
        var known = JobErrors.ClassifyKnown(error, cancel.IsCancellationRequested, lost);
        return known is null ? new(ErrorCode.QueryFailed, VerifiedReadFindings.Diagnosis(error))
            : known with { Message = SnippetWireLimits.Clip(known.Message, SnippetWireLimits.DetailLength) };
    }

    private static string VerifiedReadMessage(ErrorCode error, IReadOnlyList<VerifiedReadFinding> findings) => error switch
    {
        ErrorCode.PreflightFailed => findings.Last(finding => finding.Kind == "preflight").Evidence,
        ErrorCode.VerifyFailed => "The read failed verification. See findings for the observed changes or missing evidence.",
        ErrorCode.VerifyIncomplete => "The script returned, but final verification was interrupted.",
        ErrorCode.Cancelled => "The read was cancelled.",
        _ => findings.LastOrDefault(finding => finding.Kind == "callbackFailed")?.Evidence ?? "The script failed.",
    };

    // On the STA thread. Never throws: every failure becomes the job's error.
    private Outcome ExecuteTool(RunMessage run, List<JobFinding> findings, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        if (run.Tool is null || !services.Tools.TryGetValue(run.Tool, out var tool))
            return Outcome.Failed(new JobError(ErrorCode.InvalidArgument, $"The worker has no tool '{run.Tool}'."), 0);

        var instance = services.Connection.Instance;
        if (tool.NeedsSolidWorks && instance is null)
            return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, NoSolidWorks), 0);
        CallerContext caller;
        try
        {
            caller = CallerContext.FromCallerInfo(run.Caller);
        }
        catch (ArgumentException ex)
        {
            return Outcome.Failed(JobError.From(ErrorCode.InvalidArgument, ex), 0);
        }

        var runtime = Runtime(run, instance, caller, findings, cancel);
        try
        {
            JsonObject value;
            using (KitRuntime.Install(runtime))
                value = tool.Run(run.Payload, new ToolContext(caller, cancel));
            runtime.VerifyRead(workSucceeded: true);
            return new Outcome(value, null, clock.ElapsedMilliseconds, 0, null);
        }
#pragma warning disable CA1031 // Every failure of the job's code is the job's result, classified for the agent.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, ex);
            runtime.VerifyRead(workSucceeded: false);
            services.Log.Event("job.exception", $"{run.JobId} {ex.GetType().FullName} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
            return Outcome.Failed(JobErrors.Classify(ex, cancel.IsCancellationRequested, lost), clock.ElapsedMilliseconds,
                lost || StampLost(instance, runtime) ? instance : null);
        }
    }

    // On the STA thread. Never throws. A query that never calls Kit runs without SolidWorks; one that
    // does gets sw_not_running from the runtime. The value is walked into JSON inside Execute, with
    // the runtime still installed, so a lazy sequence that calls Kit.Read finds it.
    private Outcome ExecuteQuery(RunMessage run, CompiledQuery query, string? observeDocument,
        List<JobFinding> findings, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        var instance = services.Connection.Instance;
        CallerContext caller;
        try
        {
            caller = CallerContext.FromCallerInfo(run.Caller);
        }
        catch (ArgumentException ex)
        {
            return Outcome.Failed(JobError.From(ErrorCode.InvalidArgument, ex), 0);
        }

        long runMs = -1;
        var runtime = Runtime(run, instance, caller, findings, cancel);
        try
        {
            if (observeDocument is not null)
            {
                if (instance?.App is not ISldWorks)
                    throw new SolidWorksNotAttachedException(NoSolidWorks);
                if (services.AgentWriteGeneration is not { } generation)
                    throw new InvalidOperationException("The attached worker cannot issue document state observations.");
                cancel.ThrowIfCancellationRequested();
                var app = runtime.App;
                using var document = AgentDocuments.Resolve(app, observeDocument);
                return Run(new ObservedQueryRuntime(app, caller, generation, document, cancel));
            }
            return Run(runtime);

            Outcome Run(IKitRuntime activeRuntime)
            {
                JsonNode? value;
                using (JobCommandScope.Script())
                {
                    value = query.Execute(activeRuntime, result =>
                    {
                        runMs = clock.ElapsedMilliseconds;
                        services.Send(new PhaseMessage(run.JobId, JobPhase.Serialising));
                        return QueryResultWalker.ToJson(result, caller, cancel);
                    });
                }
                var serialiseMs = clock.ElapsedMilliseconds - runMs;
                runtime.VerifyRead(workSucceeded: true);
                var measurement = (activeRuntime as ObservedQueryRuntime)?.Complete();
                return new Outcome(value, null, clock.ElapsedMilliseconds - serialiseMs, serialiseMs, null, measurement);
            }
        }
#pragma warning disable CA1031 // Every failure of the query is the job's result, classified for the agent.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var lost = Lost(instance, ex);
            services.Log.Event("job.exception", $"{run.JobId} {ex.GetType().FullName} {ComErrors.Hex(ex.HResult)}: {ex.Message}");
            runtime.VerifyRead(workSucceeded: false);
            var (ran, serialised) = runMs < 0 ? (clock.ElapsedMilliseconds, 0L) : (runMs, clock.ElapsedMilliseconds - runMs);
            return Outcome.Failed(QueryFailure(ex, lost, cancel), ran, lost || StampLost(instance, runtime) ? instance : null, serialised);
        }
    }

    /// <summary>
    /// A query's failure (DESIGN.md §10.5): the runner's own classes first (SolidWorks lost, rejecting
    /// or not running; cancelled; Kit's refusals), then a value that cannot be returned, then what
    /// the query threw, mapped by <see cref="QueryFailures"/> (its type and message, its own lines).
    /// </summary>
    private static JobError QueryFailure(Exception exception, bool lost, CancellationToken cancel)
    {
        if (JobErrors.ClassifyKnown(exception, cancel.IsCancellationRequested, lost) is { } known)
            return known;
        if (exception is QueryValueException value && !cancel.IsCancellationRequested)
            return new JobError(ErrorCode.QueryFailed, value.Message);
        var mapped = QueryFailures.FromException(exception, cancel);
        return new JobError(mapped.Code, mapped.Message);
    }

    /// <summary>A query's script and optional translated observation target. The bridge owns the deadline.</summary>
    private static (string Code, string? ObserveDocument) QueryArguments(JsonElement payload)
    {
        var args = new Payload(payload, "sw_query");
        var code = args.RequiredString("code");
        _ = args.OptionalInt("timeoutSeconds", 30, 1, 300);
        var target = args.OptionalString("observeDocument");
        if (target is not null && (string.IsNullOrWhiteSpace(target) || target.Length > 32_767 || target.Any(char.IsControl)))
            throw new ArgumentException("observeDocument must name a live part.", nameof(payload));
        args.RejectUnknown();
        return (code, target);
    }

    private JobKitRuntime Runtime(RunMessage run, AttachedInstance? instance, CallerContext caller, List<JobFinding> findings, CancellationToken cancel) => new(
        () => instance?.App as ISldWorks ?? throw new SolidWorksNotAttachedException(NoSolidWorks),
        caller,
        app =>
        {
            var state = services.StateFor(instance!);
            return new HiddenDoc<ModelDoc2>(
                new SldWorksHiddenDocHost(app, instance!.Pid, instance.Started),
                state.Journal,
                state.Leftovers,
                state.Unrestored,
                services.Log,
                services.Time,
                new HiddenDocOptions(opening => services.Send(new PhaseMessage(run.JobId, opening ? JobPhase.OpeningDocument : JobPhase.Running)), services.TestDelayOpen, finding =>
                {
                    if (!findings.Contains(finding))
                        findings.Add(finding);
                }, services.TestDelayWork));
        },
        cancel,
        instance?.App is ISldWorks stampApp ? new CheapReadStamp(() => ReadSessionStamp.Capture(stampApp), findings) : null);

    internal bool Lost(AttachedInstance? instance, Exception ex)
    {
        // Every job catch site asks this, on the STA or after it: a fault is noted even when the site reports another code.
        if (ComErrors.IsServerFault(ex))
            Interlocked.Increment(ref _faultsFailing);
        if (instance is null)
            return false;
        if (!ReferenceEquals(services.Connection.Instance, instance))
            return true;
        if (!ComErrors.IsDisconnect(ex))
            return false;
        // Once lost, lost for the rest of the job: each ask of a SolidWorks that fails costs time.
        if (_lostAnswered || !services.Connection.SurvivedDisconnect(instance, ex))
            return _lostAnswered = true;
        _documentClosed ??= JobErrors.DocumentClosedMessage;
        _closedUnder = instance;
        return false;
    }

    // A disconnect the read stamp met after the work, decided the same way.
    private bool StampLost(AttachedInstance? instance, JobKitRuntime runtime) =>
        runtime.ReadVerificationDisconnect is { } error && Lost(instance, error);

    // For a site that only names a failure: asked only about a disconnect, so that nothing else is recorded twice.
    private bool Gone(AttachedInstance? instance, Exception error) => ComErrors.IsDisconnect(error) && Lost(instance, error);

    private void NoteServerFault() => Interlocked.Increment(ref _faultsSeen);

    /// <summary>The jobs whose reads around a write, and whose snippet, may hold <c>CommandInProgress</c> (SPEC/12).</summary>
    internal static bool IsWriteTool(string? tool) =>
        tool is UnrestrictedSnippetRequest.Tool or UnrestrictedSnippetActRequest.Tool or AgentWriteRequest.Tool or AgentWriteActRequest.Tool
            or AgentDocumentTools.CleanupPreflight or AgentDocumentTools.CleanupAct or AgentDocumentTools.Checkpoint;

#if DEBUG
    // SPEC/12: a test instance's log says, for each write job with the one walk on, how often it gave way to the two walks.
    private OneWalkCount? OneWalkLog(RunMessage run) =>
        services.DataRoot.Instance is not null && IsWriteTool(run.Tool) && Verification.CheaperReads.Uses(Verification.CheaperRead.OneWalk)
            ? new($"{run.JobId}", run.Tool, services.Log.Event)
            : null;

    private sealed class OneWalkCount(string jobId, string? tool, Action<string, string> log) : IDisposable
    {
        private readonly int _before = AgentDocuments.OneWalkFallbacks;

        public void Dispose() => log("job.oneWalkFallbacks", $"{jobId} {tool} {AgentDocuments.OneWalkFallbacks - _before}");
    }
#endif

    // On the STA, around one job's work. Every job first retries a flag restore that did not take.
    private JobCommandScope? CommandScope(RunMessage run)
    {
        if (services.Connection.Instance is not { App: ISldWorks } instance)
            return null;
        RetryCommandFlag();
        RetryPreferences();
        if (!IsWriteTool(run.Tool))
            return IsReadJob(run) ? ReadCommandScope(run, instance) : null;
#if DEBUG
        // A write's preflight and act read the same file, which nothing changes between them.
        Verification.CheaperReads.Load(services.DataRoot, services.Log.Event);
#endif
        var mode = CommandInProgressSetting.For(services.DataRoot, services.Log.Event);
        services.Log.Event("job.commandInProgress", $"{run.JobId} {run.Tool} {mode}");
        // A test instance also logs what the flag really read around the snippet, so an A/B run can discard mismatches.
        Action<string>? observed = services.DataRoot.Instance is null ? null :
            seen => services.Log.Event("job.commandInProgressSnippet", $"{run.JobId} {seen}");
        return JobCommandScope.Begin(services.SettingsFor(instance), services.StateFor(instance).Journal, mode, observed);
    }

    /// <summary>The jobs that only read: sw_query, the read-only snippets and extension reads, and sw_feature_tree.</summary>
    internal static bool IsReadJob(RunMessage run) => run.Kind is JobKind.Query or JobKind.Snippet || run.Tool == FeatureTreeTool.ToolName;

    // SPEC/12 "CommandInProgress in reads": the flag over SW-Agent's own part of a read, never while the user is busy.
    private JobCommandScope? ReadCommandScope(RunMessage run, AttachedInstance instance)
    {
        if (CommandInProgressSetting.For(services.DataRoot, services.Log.Event) == CommandInProgressMode.Off ||
            !ReadCommandFlagSetting.On(services.DataRoot, services.Log.Event))
        {
            return null;
        }
        var app = (ISldWorks)instance.App;
        var settings = services.SettingsFor(instance);
        var journal = services.StateFor(instance).Journal;
        services.Log.Event("job.commandInProgress", $"{run.JobId} {run.Tool} reads");
        return JobCommandScope.BeginRead(settings, journal,
            new ReadJobFlag(settings, journal, () => InteractivePrecheck.FindBusy(app, instance.Pid) is not null, services.Time));
    }

    private void RetryPreferences()
    {
        if (services.Connection.Instance is { App: ISldWorks } instance)
        {
            using var brief = services.Sta.Filter.Brief(CommandInProgressScope.IdleTryWindow);
            PreferenceRestore.Retry(services.StateFor, instance, services.SettingsFor);
        }
    }

    // Tool jobs are the ones that run snippets that may write; a query or a verified read cannot set an option.
    private SnippetOptionWatch? WatchOptions(RunMessage run, Action<JobFinding> report)
    {
        if (run.Kind != JobKind.Tool || services.Connection.Instance is not { App: ISldWorks } instance)
            return null;
        return SnippetOptionWatch.Begin(() => services.SettingsFor(instance), () => services.StateFor(instance).Journal, report,
            () => services.Sta.Filter.Brief(CommandInProgressScope.IdleTryWindow));
    }

    private void RetryCommandFlag()
    {
        if (services.Connection.Instance is { App: ISldWorks } instance)
            CommandInProgressScope.RetryAbandoned(services.StateFor, instance, services.SettingsFor);
    }

    /// <summary>The jobs that change documents: only their results say what the flag is afterwards.</summary>
    internal static bool IsActTool(string? tool) =>
        tool is UnrestrictedSnippetActRequest.Tool or AgentWriteActRequest.Tool or AgentDocumentTools.CleanupAct;

    // How long a flag read for the receipt is retried while SolidWorks rejects calls: then it is unknown.
    private static readonly TimeSpan ReceiptReadWindow = TimeSpan.FromMilliseconds(300);

    // Null for a job that changes nothing, or when the flag cannot be read soon. In every mode: the open-session capture holds
    // the flag too (#60).
    private bool? ReadCommandFlag(RunMessage run)
    {
        if (!IsActTool(run.Tool) || services.Connection.Instance is not { App: ISldWorks } instance)
            return null;
        using var phase = JobMeasurements.Phase("commandFlagReceipt");
        using var brief = services.Sta.Filter.Brief(ReceiptReadWindow);
        try { return services.SettingsFor(instance).CommandInProgress; }
#pragma warning disable CA1031 // Only for the receipt: it never fails the job, whose own calls report a lost SolidWorks.
        catch (Exception) { return null; }
#pragma warning restore CA1031
    }

    private JobFinding? CommandFlagFinding(RunMessage run, bool? before)
    {
        if (!IsActTool(run.Tool))
            return null;
        var after = ReadCommandFlag(run);
        if (services.DataRoot.Instance is not null)
            services.Log.Event("job.commandInProgressAfter",
                $"{run.JobId} before={before?.ToString() ?? "unknown"} after={after?.ToString() ?? "unknown"}");
        var owed = services.Connection.Instance is { App: ISldWorks } instance &&
            CommandInProgressScope.OwesFalse(services.StateFor(instance).Journal);
        return DescribeCommandFlag(owed, before, after);
    }

    /// <summary>What an act's result says about the flag, or nothing when it is not known to be on and nothing is owed.</summary>
    internal static JobFinding? DescribeCommandFlag(bool owed, bool? before, bool? after)
    {
        // A flag that reads false owes nothing; unread, it matters only while SW-Agent still owes its `false`.
        if (after == false || (!owed && after != true))
            return null;
        var what = owed ? "SW-Agent could not switch it off yet and goes on trying." :
            before == true ? "It was already on before this write, and SW-Agent holds nothing now." :
            "It came on during this write and SW-Agent holds nothing now: the snippet or an add-in set it, or SolidWorks kept it.";
        var state = after == true ? "is on" : "may be on";
        return new(JobFinding.CommandInProgressOn, "", $"SolidWorks' CommandInProgress flag {state}, so parts of its screen and menus " +
            "may not update. " + what + " If SolidWorks behaves oddly, restart SolidWorks: that clears it.");
    }

    private async Task<Outcome> OnStaAsync(RunMessage run, Func<Outcome> execute)
    {
        var queued = Stopwatch.StartNew();
        try
        {
            return await services.Sta.RunAsync(() =>
            {
                var queueMs = queued.ElapsedMilliseconds;
                if (services.ReplayRunning?.Invoke() == true)
                    return Outcome.Failed(new JobError(ErrorCode.SwBusy, ReplayRunningMessage), 0) with { ExecutionSkipped = true };
                if (run.ReportExecutionStart)
                    services.Send(new RunStartedMessage(run.JobId));
                using var measurements = new KitMeasurements();
                using var job = JobMeasurements.Start();
                using var faults = ComErrors.CountServerFaults(NoteServerFault); // faults caught anywhere in the job's STA work
                var attached = services.Connection.Instance;
                if (services.WorkerGeneration is { } generation && attached is not null)
                {
                    var identity = new InstanceRef(attached.Pid, attached.Started);
                    AgentDocuments.SetOwnershipPublisher(artifacts =>
                        CleanupTimingJournal.RecordGenerationOwnershipInventory(services.DataRoot.ResultsDir, new(generation, artifacts, identity)));
                }
                try
                {
                    if (run.OwnedStagePlan is null && run.CaptureOwnershipInventory &&
                        services.Connection.Instance is { } instance)
                    {
                        try
                        {
                            CaptureOwnershipInventory(run);
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException)
                        {
                            var lost = Lost(instance, error);
                            return Outcome.Failed(lost ? new JobError(ErrorCode.SwLost, NoSolidWorks) :
                                new JobError(ErrorCode.PreflightFailed, "SW-Agent could not record the ownership inventory before running the guarded write stage."),
                                0, lost ? instance : null);
                        }
                    }
                    using var command = CommandScope(run);
#if DEBUG
                    using var walks = OneWalkLog(run);
#endif
                    var optionNotes = new List<JobFinding>();
                    using var options = WatchOptions(run, optionNotes.Add);
                    var flagBefore = ReadCommandFlag(run);
                    var outcome = execute();
                    if (JobCommandScope.Read is { } read)
                    {
                        services.Log.Event("job.readCommandFlag", string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"{run.JobId} slices={read.Slices} longestMs={read.Longest.TotalMilliseconds:0} totalMs={read.Total.TotalMilliseconds:0} busy={read.Busy}"));
                    }
                    // The retry once the job's SolidWorks calls have returned, then what the flag really is, for the receipt.
                    RetryCommandFlag();
                    RetryPreferences();
                    outcome = outcome with { CommandFlag = CommandFlagFinding(run, flagBefore), OptionNotes = optionNotes };
                    outcome = outcome with { SlowMember = measurements.SlowMember, SlowMemberMs = measurements.SlowMemberMs };
                    // Only a write names its route, and only a write reports where its time went.
                    return job.Route is null ? outcome : outcome with
                    {
                        Route = job.Route,
                        OpenDocuments = job.OpenDocuments,
                        QueueMs = queueMs,
                        Phases = [.. job.Phases().Select(phase => new PhaseTiming(phase.Name, phase.Ms))],
                        Calls = job.Calls() is { Count: > 0 } calls
                            ? [.. calls.Select(call => new CallTiming(call.Member, call.Count, call.Ms))] : null,
                    };
                }
                finally
                {
                    LogCaptures(run.JobId, job);
                    AgentDocuments.SetOwnershipPublisher(null);
                }
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return Outcome.Failed(new JobError(ErrorCode.SwNotRunning, "The worker is shutting down."), 0);
        }
    }

    // One line per capture of the open documents (SPEC/12), off with the development switch that turns the call timing off.
    private void LogCaptures(JobId job, JobMeasurements measurements)
    {
        if (measurements.Captures.Count == 0 || File.Exists(services.DataRoot.ScriptCallTimingOffPath))
            return;
        foreach (var capture in measurements.Captures)
            services.Log.Event("job.capture", $"{job} ms={capture.Ms} documents={capture.Documents} dirty={capture.Dirty}");
    }

    private void CaptureOwnershipInventory(RunMessage run)
    {
        if (run.CaptureOwnershipInventory && services.WorkerGeneration is { } generation &&
            services.Connection.Instance is { App: ISldWorks app })
            CleanupTimingJournal.RecordOwnershipInventory(services.DataRoot.ResultsDir, run.JobId,
                new(generation, AgentDocuments.OwnershipInventory(app)));
    }

    private void ReportLost(Outcome outcome)
    {
        if (outcome.LostInstance is { } lost)
            services.Connection.ReportLost(lost, "a call failed with a disconnect error");
    }

    private ResultMessage FailedOnSta(RunMessage run, Outcome outcome, JobError error, long compileMs, long totalMs) =>
        Failed(run, error, outcome.ExecutionSkipped ? JobTiming.Zero : outcome.Timing(compileMs, outcome.SerialiseMs, totalMs))
            with { ExecutionSkipped = outcome.ExecutionSkipped };

    private ResultMessage Failed(RunMessage run, JobError error, JobTiming timing)
    {
        if (run.Kind == JobKind.Snippet)
        {
            error = error with { Message = string.IsNullOrWhiteSpace(error.Message) ? error.Code.ToWire() :
                SnippetWireLimits.Clip(error.Message, 4096) };
        }
        services.Log.Event("job.failed", $"{run.JobId} {run.Tool ?? run.Kind.ToString()}: {error.Code.ToWire()}: {error.Message}");
        return ResultMessage.Failure(run.JobId, error, timing);
    }

    private async Task<string> WriteFullResultAsync(RunMessage run, string json)
    {
        var path = services.DataRoot.ResultPath(run.JobId);
        Directory.CreateDirectory(services.DataRoot.ResultsDir);
        await File.WriteAllTextAsync(path, json, CancellationToken.None).ConfigureAwait(false);
        return path;
    }

    // As results are written everywhere: readable non-ASCII, measured the way the bridge measures it.
    private static string ToText(JsonNode? node) => node?.ToJsonString(ResultJson.Options) ?? "null";

    private static JsonElement ToElement(JsonNode? node)
    {
        using var document = JsonDocument.Parse(ToText(node));
        return document.RootElement.Clone();
    }

    /// <summary>What running a job on the STA thread gave: a value or an error, and where the time went.</summary>
    private sealed record Outcome(JsonNode? Value, JobError? Error, long RunMs, long SerialiseMs, AttachedInstance? LostInstance,
        MeasurementState? Measurement = null)
    {
        public bool ExecutionSkipped { get; init; }

        /// <summary>What a write's receipt says when SolidWorks' <c>CommandInProgress</c> is left on (SPEC/12).</summary>
        public JobFinding? CommandFlag { get; init; }

        /// <summary>What the job's snippet did to watched SolidWorks options.</summary>
        public IReadOnlyList<JobFinding>? OptionNotes { get; init; }

        /// <summary>The relaxable rules a successful job continued past (SPEC/11 §2.3): an observed read's waiver.</summary>
        public IReadOnlyList<SafetyWaiver>? Waivers { get; init; }

        public string? SlowMember { get; init; }
        public long? SlowMemberMs { get; init; }
        public string? Route { get; init; }
        public int? OpenDocuments { get; init; }
        public long QueueMs { get; init; }
        public IReadOnlyList<PhaseTiming>? Phases { get; init; }
        public IReadOnlyList<CallTiming>? Calls { get; init; }

        internal JobTiming Timing(long compileMs, long serialiseMs, long totalMs) => new(compileMs, RunMs, serialiseMs, totalMs)
        {
            SlowMember = SlowMember,
            SlowMemberMs = SlowMemberMs,
            Route = Route,
            OpenDocuments = OpenDocuments,
            Phases = Route is null ? null : AllPhases(compileMs, serialiseMs, totalMs),
            Calls = Calls,
        };

        // The STA thread's phases between the job's compile, queue and serialisation, then what none of them covers, so that
        // they add up to the job's worker time.
        private PhaseTiming[] AllPhases(long compileMs, long serialiseMs, long totalMs)
        {
            PhaseTiming[] known = [new("compile", compileMs), new("staQueue", QueueMs), .. Phases ?? [], new("serialise", serialiseMs)];
            return [.. known.Where(phase => phase.Ms > 0), new("unattributed", Math.Max(0, totalMs - known.Sum(phase => phase.Ms)))];
        }

        public static Outcome Failed(JobError error, long runMs, AttachedInstance? lost = null, long serialiseMs = 0) => new(null, error, runMs, serialiseMs, lost);
    }
}
