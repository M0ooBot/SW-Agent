using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Safety;
using SwAgent.Bridge.Slots;
using SwAgent.Bridge.Timing;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Mcp;

/// <summary>The dispatcher's timings (SPEC/01 §5.3); tests shorten them.</summary>
/// <param name="InlineWindow">How long a SolidWorks call waits for its job before answering <c>pending</c>.</param>
internal sealed record DispatcherOptions(TimeSpan InlineWindow)
{
    /// <summary>The longest time between two MCP progress notifications of a call that has a progress token (SPEC/02 §10.6).</summary>
    public TimeSpan ProgressKeepAlive { get; init; } = JobProgress.KeepAlive;

    /// <summary>The spec's 20 s.</summary>
    public static DispatcherOptions Default { get; } = new(TimeSpan.FromSeconds(20));
}

/// <summary>What the dispatcher needs.</summary>
/// <param name="Catalog">The tool definitions.</param>
/// <param name="Slots">The instance slots: their job queues, and the <c>user</c> slot's state for <c>sw_status</c>.</param>
/// <param name="Knowledge">The knowledge tools.</param>
/// <param name="KitHelp">The Kit reference.</param>
/// <param name="Cut">The result cap.</param>
/// <param name="Timing">The timing log; null in tests that do not check it.</param>
/// <param name="Versions">The versions <c>sw_status</c> reports.</param>
/// <param name="Drives">Mapped-drive answers for rendering paths for WSL callers.</param>
/// <param name="Log">The bridge log.</param>
/// <param name="Options">The timings.</param>
internal sealed record DispatcherServices(
    ToolCatalog Catalog,
    BridgeSlots Slots,
    KnowledgeService Knowledge,
    KitHelp KitHelp,
    ResultCut Cut,
    TimingLog? Timing,
    BridgeVersions Versions,
    IPathSystem? Drives,
    IBridgeLog Log,
    DispatcherOptions Options)
{
    public ChangeHistory? Changes { get; init; }
    public ChangeHistory? StudyChanges { get; init; }
    public ClientJobLedger? ServiceJobs { get; init; }

    /// <summary>The recent observed reads (SPEC/11 §6.1 item 6); null where the host keeps none.</summary>
    public ObservedReadHistory? ObservedReads { get; init; }

    /// <summary>The read-pending ledger of Ask mode (SPEC/11 §6.1 item 7); null where the host keeps none (Ask then refuses observed reads).</summary>
    public ReadReviews? ReadReviews { get; init; }

    /// <summary>The session allowances <c>sw_status</c> lists (SPEC/11 §8.3); null where the host keeps none.</summary>
    public SessionAllowances? Allowances { get; init; }
    public Func<HeldWrite?>? StudyStatus { get; init; }

    public WriteAdmission? Writes { get; init; }

    public ServiceGrants? Grants { get; init; }
    public string? ExtensionDataRoot { get; init; }
    public int CurrentExtensionApi { get; init; } = ExtensionJobs.CurrentExtensionApi;
    public ExtensionLifecycle? ExtensionLifecycle { get; init; }
    public ExtensionRouter? ExtensionRouter { get; init; }
    public ExtensionCatalog? ExtensionCatalog { get; init; }

    public BridgeObservations? Observations { get; init; }

    public Func<CallObservation, ObservedCallFlags>? ObserveCompletion { get; init; }

    /// <summary>The user's safety mode (SPEC/11 §5); Guarded until the tray setting provides it.</summary>
    public ISafetyModeSource SafetyModes { get; init; } = GuardedSafetyModeSource.Instance;

    /// <summary>How many agent sessions are connected (for <c>sw_status</c>).</summary>
    public Func<int> Sessions { get; init; } = () => 0;

    /// <summary>The SolidWorks options SW-Agent changed and has not set back.</summary>
    public Func<IReadOnlyList<string>> UnrestoredOptions { get; init; } = () => [];

    /// <summary>Whether the bridge runs elevated (SPEC/02 §9.3).</summary>
    public bool BridgeElevated { get; init; }

    /// <summary>Called at the start of every tool call (<c>status.json</c>'s <c>lastCallAt</c>).</summary>
    public Action? Called { get; init; }

    /// <summary>The clock (the progress keep-alive).</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The knowledge state for <c>sw_status</c> (<see cref="KnowledgeUpdater.Status"/>); its current version is read live from <see cref="Knowledge"/>.</summary>
    public Func<KnowledgeStatus> KnowledgeState { get; init; } = () => KnowledgeStatus.None;

    /// <summary>The user's safety mode for <c>sw_status</c> (SPEC/11 §5.1 item 7); Guarded, never set, when the host has none.</summary>
    public Func<StoredSafetyMode> SafetyMode { get; init; } = () => StoredSafetyMode.Default;
}

/// <summary>
/// Answers <c>tools/call</c> for every session (SPEC/01 §7): checks the arguments against the shared
/// definitions, sends SolidWorks tools to the job queue (answering within the 20 s inline window, else
/// <c>pending</c>), answers <c>sw_status</c> from the cache and the knowledge tools and <c>kit_help</c>
/// in the bridge, off the caller's thread; caps every result at 20,000 characters and writes one
/// timing-log line per call.
/// </summary>
internal sealed class ToolDispatcher(DispatcherServices services)
{
    /// <summary>The deadlines of the read tools (SPEC/01 §5.3): compute 30 s, each document open 10 min.</summary>
    public static readonly JobDeadlines ReadToolDeadlines = new(30_000, 600_000);

    private const int DefaultQueryTimeoutSeconds = 30;

    // The sw_run_snippet arguments that make a call a negotiated (agent-v1) write.
    private static readonly string[] NegotiationArguments = ["writeContract", "recoveryPolicy", "requestKey", "expectedState", "batch", "priorChangeId"];

    /// <summary>Answers one tool call.</summary>
    /// <param name="session">The calling session.</param>
    /// <param name="request">The call.</param>
    /// <param name="cancellationToken">The request's cancellation (the client cancelled or went away); a job keeps running.</param>
    /// <param name="progress">Where MCP progress goes when the call carries <c>_meta.progressToken</c> (SPEC/02 §10.6); null: none is sent.</param>
    /// <returns>The MCP result: the JSON result as text, <c>isError</c> when not ok.</returns>
    public async Task<CallToolResult> CallAsync(AgentSession session, CallToolRequestParams request, CancellationToken cancellationToken, IProgressSink? progress = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        var started = services.Observations?.BeginCall(session.SessionId);
        var clock = services.Time.GetTimestamp();
        try
        {
            services.Called?.Invoke();
            var answer = await AnswerAsync(session, request, progress, cancellationToken).ConfigureAwait(false);
            answer = answer with { Result = QueueHolder.ForViewer(answer.Result, session.SessionId) };
            // Every refusal an agent sees carries its rule and what the mode policy makes of it (SPEC/11 §2.2).
            // A change read back through sw_change is worded for the mode it was admitted with, not the mode now.
            answer = answer with { Result = SafetyRefusals.Annotate(answer.Result, answer.FrozenMode ?? services.SafetyModes.Current, answer.JobTool ?? request.Name,
                userModeApplies: answer.Service is null) };
            // Each tool caps its answer, naming the file for the whole result by its job or change. Every answer passes this cap as
            // well, so a path that forgets its own can never send a client more (issue #18).
            answer = answer with { Result = services.Cut.Apply(answer.Result, answer.Job?.WholeResultName ?? answer.ChangeId ?? JobId.New().Value, session.Caller) };
            var text = answer.Result.ToJsonString();
            List<ContentBlock> content = [new TextContentBlock { Text = text }];
            Log(session, request.Name, started, answer, text.Length, clock, hints =>
            {
                if (hints.Count == 0)
                    return text.Length;
                content = BuildContent(session, answer, text, hints, out var deliveredCharacters);
                return deliveredCharacters;
            });
            return new CallToolResult { Content = content, IsError = !answer.Result.Ok };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log(session, request.Name, started, new(ToolResult.Failure(ErrorCode.Cancelled, "The call was cancelled.")), 0, clock);
            throw;
        }
        finally
        {
            if (started is not null)
                services.Observations!.AbandonCall(started);
        }
    }

    private List<ContentBlock> BuildContent(AgentSession session, Answer answer, string text, IReadOnlyList<string> hints, out int characters)
    {
        var hintLength = hints.Sum(hint => hint.Length);
        if (answer.Result.Ok && text.Length > ResultText.MaxResultChars - hintLength)
        {
            var file = answer.Job?.WholeResultName ?? answer.ChangeId ?? JobId.New().Value;
            text = services.Cut.Apply(answer.Result, file, session.Caller, ResultText.MaxResultChars - hintLength).ToJsonString();
        }
        List<ContentBlock> content = [new TextContentBlock { Text = text }];
        characters = text.Length;
        foreach (var hint in hints)
        {
            if (string.IsNullOrWhiteSpace(hint) || hint.Length > ResultText.MaxResultChars - characters)
                continue;
            content.Add(new TextContentBlock { Text = hint });
            characters += hint.Length;
        }
        return content;
    }

    internal async Task<ToolResult> DispatchServiceAsync(AgentSession session, CallToolRequestParams request, ToolArguments args,
        ExtensionInvocation? extension = null)
    {
        if (extension is not null && services.ExtensionLifecycle is { } lifecycle &&
            await lifecycle.PrepareWorkerAsync(extension).ConfigureAwait(false) is { } refusal)
            return refusal;
        session.ServiceDispatch!.Cancellation.ThrowIfCancellationRequested();
        var answer = await AnswerAsync(session, request, null, CancellationToken.None, args, extension).ConfigureAwait(false);
        var id = session.ServiceDispatch!.JobId.Value;
        // Service clients keep Guarded behaviour in every mode (SPEC/11 §5.2 item 6).
        var result = SafetyRefusals.Annotate(QueueHolder.ForViewer(answer.Result, session.SessionId), SafetyMode.Guarded, tool: null,
            userModeApplies: false);
        return services.Cut.Apply(result, id, session.Caller);
    }

    private async Task<Answer> AnswerAsync(AgentSession session, CallToolRequestParams request, IProgressSink? progress, CancellationToken cancellationToken,
        ToolArguments? bound = null, ExtensionInvocation? extension = null)
    {
        if (services.Catalog.Find(request.Name, services.Grants?.DeveloperEnabled == true) is not { } tool)
        {
            ExtensionRouteStatus? route = null;
            if (session.ServiceDispatch is null && services.ExtensionCatalog is { } extensions &&
                await extensions.CallAsync(session, request, progress, cancellationToken, started => route = started).ConfigureAwait(false) is { } routed)
                return new(routed, Route: route, CatalogTool: true);
            return new(ToolResult.Failure(ErrorCode.NotFound, $"SW-Agent has no tool '{request.Name}'."));
        }

        ToolArguments args;
        try
        {
            args = bound ?? ToolArguments.Bind(tool, request.Arguments);
        }
        catch (ToolArgumentException ex)
        {
            return new(ToolResult.Failure(ErrorCode.InvalidArgument, ex.Message));
        }

        var inline = session.ServiceDispatch is null ? services.Options.InlineWindow : Timeout.InfiniteTimeSpan;
        switch (request.Name)
        {
            case ServiceGrants.ToolName:
                return new(services.Grants!.Ask(session, args.String("service")!, args.String("effects")!, args.Int("minutes", 10)));
            case "sw_status":
                var user = services.Slots.User;
                var status = StatusTool.Answer(user.Supervisor.Snapshot(), user.Scheduler.Running, session.Caller, services.Versions,
                    services.KnowledgeState() with { Current = services.Knowledge.PackageVersion }, services.Drives,
                    new StatusExtras(services.Sessions(), services.BridgeElevated, args.String("detail") == "full")
                    {
                        SafetyMode = services.SafetyMode(),
                        Allowances = services.Allowances?.Describe(session.SessionId),
                        UnrestoredOptions = services.UnrestoredOptions(),
                    });
                status = status.WithField("queue", QueueStatus.Answer(services.Slots.All, services.Time.GetUtcNow()));
                if (services.Changes?.SlotStatus is { } write)
                    status = status.WithField("writeChange", write.ToJson());
                if (services.StudyStatus?.Invoke() is { } studyWrite)
                    status = status.WithField("studyWriteChange", studyWrite.ToJson());
                // SPEC/11 §7.4: a floor breach of an unrestricted snippet is shown to its session once, at its next status read.
                if (services.Writes?.TakeFloorBreaches(session.SessionId) is { } breaches)
                    status = status.WithField("floorBreaches", breaches);
                if (args.String("detail") == "full" && services.ExtensionDataRoot is { } extensionRoot)
                {
                    status = status.WithField("extensionApis", new JsonArray([.. Enumerable.Range(
                        ExtensionJobs.MinimumExtensionApi(services.CurrentExtensionApi), Math.Min(2, services.CurrentExtensionApi))
                        .Select(api => (JsonNode?)JsonValue.Create(api))]));
                    try { status = status.WithField("extensions", ExtensionFaults.Status(extensionRoot, services.Grants?.DeveloperEnabled == true, services.CurrentExtensionApi)); }
                    catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                    {
                        status = status.WithField("extensionStatusError", JsonValue.Create(error.Message));
                    }
                }
                return new(status);
            case "sw_query":
                // SPEC/02 §3.2: every SolidWorks tool goes to the user slot; Debug --test-slots lets a query name another (§3.4).
                var slot = services.Slots.User;
                if (args.Has(ToolCatalog.SlotArgument))
                {
                    var name = args.String(ToolCatalog.SlotArgument);
                    if (!SlotId.TryParse(name, out var id) || id == SlotId.Study || services.Slots.Find(id) is not { } named)
                        return new(ToolResult.Failure(ErrorCode.InvalidArgument, $"sw_query: there is no slot '{name}'; the slots are: {string.Join(", ", services.Slots.All.Select(s => s.Id))}."));
                    slot = named;
                }
                var timeout = args.Int("timeoutSeconds", DefaultQueryTimeoutSeconds);
                var queryPayload = args.ToPayload(ToolCatalog.SlotArgument);
                if (args.String("observeDocument") is { } observedTarget)
                {
                    if (!WriteCapabilityStatus.Supports(slot.Supervisor.Snapshot(), AgentWriteRequest.StatePreconditionCapability))
                        return new(ToolResult.Failure(ErrorCode.PreflightFailed,
                            "The attached worker does not advertise document state observations. Check sw_status.writeCapabilities."));
                    string target;
                    try { target = AgentWriteArguments.Target(observedTarget, session.Caller); }
                    catch (Exception error) when (error is ArgumentException or PathFormatException)
                    {
                        return new(ToolResult.Failure(ErrorCode.InvalidArgument, error.Message));
                    }
                    var withObservation = JsonNode.Parse(queryPayload.GetRawText())!.AsObject();
                    withObservation["observeDocument"] = target;
                    queryPayload = JsonSerializer.SerializeToElement(withObservation);
                }
                return await RunJobAsync(slot, session, request.Name, JobKind.Query, queryPayload, new JobDeadlines(timeout * 1000, ReadToolDeadlines.OpenMs), JobResultReader.Client, progress, cancellationToken).ConfigureAwait(false);
            case SnippetRequest.Tool:
                if (args.Has(ReadVerifications.Field) && args.String("effects") != "read-only")
                    return new(ToolResult.Failure(ErrorCode.InvalidArgument,
                        "verification applies to read-only snippets only. Omit it for a write."));
                if (args.String("effects") == UnrestrictedSnippetRequest.Effect)
                    return await RunUnrestrictedAsync(session, args, inline, extension, cancellationToken).ConfigureAwait(false);
                var negotiated = args.String("writeContract") == AgentWriteArguments.Contract;
                string[] negotiation = [.. NegotiationArguments.Where(args.Has)];
                if (negotiation.Length > 0)
                {
                    if (!negotiated || !args.Has("recoveryPolicy") || args.String("effects") == "read-only")
                        return new(ToolResult.Failure(ErrorCode.InvalidArgument,
                            $"{string.Join(" and ", negotiation)} {(negotiation.Length == 1 ? "makes" : "make")} this a negotiated write. " +
                            "Negotiated writes require writeContract agent-v1, an explicit recoveryPolicy, and a write effect. " +
                            $"Omit {string.Join(" and ", negotiation)} for a read-only snippet."));
                    if (services.Writes is not { } agentWrites)
                        return new(ToolResult.Failure(ErrorCode.PreflightFailed, "The write gate is unavailable."));
                    AgentWriteArguments arguments;
                    ChangeRequestBinding? requestBinding;
                    try
                    {
                        arguments = AgentWriteArguments.Bind(args, session.Caller);
                        requestBinding = arguments.BindKey(args.String("requestKey"));
                    }
                    catch (Exception error) when (error is ArgumentException or PathFormatException)
                    {
                        return new(ToolResult.Failure(ErrorCode.InvalidArgument, error.Message));
                    }
                    var answer = await agentWrites.RunAgentAsync(session, arguments, requestBinding, args.ToPayload(),
                        inline, cancellationToken, extension).ConfigureAwait(false);
                    return WriteAnswer(answer, session);
                }
                if (args.ObjectValue("params").TryGetProperty("preferences", out _))
                    return new(ToolResult.Failure(ErrorCode.InvalidArgument,
                        "params.preferences requires an agent-v1 in-memory edit."));
                if (args.String("activeConfiguration") != "restore")
                    return new(ToolResult.Failure(ErrorCode.InvalidArgument,
                        "Legacy snippets accept activeConfiguration restore. Use an advertised agent-v1 write to require a named configuration."));
                var payload = args.ToPayload("timeoutMinutes");
                if (args.String("effects") is "edits-open-document" or "writes-new-files" or "modifies-models")
                {
                    WritePreflightRequest? scope = null;
                    string? closedProfileError = null;
                    var explicitOpenSave = args.String("effects") == "modifies-models" &&
                        args.String("code")?.Trim() == LivePartDimensionEdit.SaveCode;
                    if (args.String("effects") != "edits-open-document" && !explicitOpenSave)
                    {
                        try { scope = WritePreflightRequest.FromSnippet(payload, session.Caller); }
                        catch (ArgumentException ex) { closedProfileError = ex.Message; }
                    }
                    DocumentWriteInspection? inspection = null;
                    LivePartDimensionEdit? liveEdit = null;
                    UntitledPartFirstSave? firstSave = null;
                    if (scope is null)
                    {
                        try
                        {
                            inspection = DocumentWriteInspection.Bind(payload, session.Caller, closedProfileError);
                            liveEdit = LivePartDimensionEdit.Bind(payload, inspection);
                            firstSave = UntitledPartFirstSave.Bind(payload, inspection, session.Caller);
                        }
                        catch (ArgumentException ex) { return new(ToolResult.Failure(ErrorCode.InvalidArgument, ex.Message)); }
                    }
                    if (services.Writes is not { } writes)
                        return new(ToolResult.Failure(ErrorCode.BridgeUnavailable, "The write preflight is unavailable."));
                    var original = args.ToPayload();
                    var report = await (inspection is not null
                        ? writes.InspectDocumentWriteAsync(session, inspection, original, inline, cancellationToken,
                            liveEdit, firstSave)
                        : writes.RunAsync(session, scope!, original, inline, cancellationToken)).ConfigureAwait(false);
                    return new(services.Cut.Apply(report, report.ToJson()["changeId"]?.GetValue<string>() ?? JobId.New().Value, session.Caller), Effect: "write");
                }
                SnippetRequest snippet;
                try { snippet = SnippetRequest.Parse(payload, session.Caller); }
                catch (ArgumentException ex) { return new(ToolResult.Failure(ErrorCode.InvalidArgument, ex.Message)); }
                var minutes = args.Int("timeoutMinutes", 10);
                // SPEC/11 §6.1: the verification is decided here, up front, under the mode the read is admitted with. Extensions and
                // service clients keep Guarded behaviour (§5.2 item 6).
                // Read before the mode: a stricter mode published after this read is seen by the review's admission check (SPEC/11 §5.2 item 5).
                var readTightenings = services.ReadReviews?.Gate.Tightenings ?? 0;
                var readMode = SafetyModePolicy.Effective(services.SafetyModes.Current, extension is not null || session.ServiceDispatch is not null);
                var verification = ObservedReads.Decide(args.Has(ReadVerifications.Field) ? snippet.Verification : null, readMode,
                    WriteCapabilityStatus.Supports(services.Slots.User.Supervisor.Snapshot(), ReadVerifications.ObservedReadCapability));
                if (verification.Refusal is { } observedRefusal)
                    return new(observedRefusal, FrozenMode: readMode);
                payload = ObservedReads.Payload(payload, verification.Verification);
                if (verification.Asks)
                    return await AskObservedReadAsync(session, snippet, payload, minutes, readTightenings, progress, cancellationToken).ConfigureAwait(false);
                if (extension is not null)
                    payload = JsonSerializer.SerializeToElement(new { verifiedSnippet = payload, extension }, JsonSerializerOptions.Web);
                var read = await RunJobAsync(services.Slots.User, session, request.Name, JobKind.Snippet, payload,
                    new JobDeadlines(minutes * 60_000, ReadToolDeadlines.OpenMs), JobResultReader.Client, progress, cancellationToken, snippet.Targets).ConfigureAwait(false);
                if (verification.Verification != ReadVerification.Verified && read.Job is { } readJob)
                    services.ObservedReads?.Track(readJob, session, snippet, readMode, verification.Verification == ReadVerification.Observed);
                return read with { FrozenMode = readMode };
            case AgentWriteArguments.DescribeTool:
                var documentSlot = services.Slots.User;
                var snapshot = documentSlot.Supervisor.Snapshot();
                if (!WriteCapabilityStatus.Supports(snapshot, AgentDocumentTools.Capability))
                    return new(WriteAdmission.WriteDiagnostic(snapshot.Connection?.Revision, "live-document-inspection",
                        [args.String("target")!], "capability", "The attached worker lacks scoped live document inspection.",
                        "Check sw_status.writeCapabilities for supported routes.", ruleId: SafetyRules.PlumbingWorkerCapability));
                string normalizedTarget;
                try { normalizedTarget = AgentWriteArguments.Target(args.String("target")!, session.Caller); }
                catch (Exception error) when (error is ArgumentException or PathFormatException)
                {
                    return new(WriteAdmission.WriteDiagnostic(snapshot.Connection?.Revision, "live-document-inspection",
                        [args.String("target")!], "request", error.Message, "Supply an explicit live path, doc:Title, or current documentRef.",
                        code: ErrorCode.InvalidArgument));
                }
                var described = await RunJobAsync(documentSlot, session, AgentDocumentTools.Describe, JobKind.Tool,
                    JsonSerializer.SerializeToElement(new { target = normalizedTarget }), ReadToolDeadlines, JobResultReader.Client,
                    progress, cancellationToken).ConfigureAwait(false);
                return DescribeFailure(described, normalizedTarget, snapshot.Connection?.Revision);
            case AgentWriteArguments.CheckpointTool:
                if (services.Writes is not { } checkpointWrites)
                    return new(ToolResult.Failure(ErrorCode.PreflightFailed, "The write gate is unavailable."));
                string documentRef;
                try { documentRef = AgentWriteArguments.DocumentRef(args.String("documentRef")!); }
                catch (ArgumentException error)
                {
                    return new(WriteAdmission.WriteDiagnostic(services.Slots.User.Supervisor.Snapshot().Connection?.Revision,
                        "live-document-checkpoint", [args.String("documentRef")!], "request", error.Message,
                        "Use sw_describe_document to obtain a current reference.", code: ErrorCode.InvalidArgument));
                }
                return WriteAnswer(await checkpointWrites.CheckpointAsync(session, documentRef,
                    services.Options.InlineWindow, cancellationToken).ConfigureAwait(false), session);
            case AgentWriteArguments.CleanupTool:
                if (services.Writes is not { } cleanupWrites)
                    return new(ToolResult.Failure(ErrorCode.PreflightFailed, "The write gate is unavailable."));
                // SPEC/11 §6.6 item 4: changeId is optional; without it, each artifact may come from any completed change of this session.
                var origin = args.String("changeId");
                var artifacts = args.Strings("artifactRefs")!;
                if (origin is not null && !ChangeHistory.IsId(origin) || !AgentCleanupRequest.ValidArtifactRefs([.. artifacts]))
                    return new(WriteAdmission.WriteDiagnostic(services.Slots.User.Supervisor.Snapshot().Connection?.Revision,
                        "owned-untitled-part-close", [.. origin is null ? Array.Empty<string>() : [origin], .. artifacts], "request",
                        "Supply the distinct artifact references, and optionally the change ID they all come from.",
                        "Read the originating changes with sw_change and use their artifact references.", code: ErrorCode.InvalidArgument));
                return WriteAnswer(await cleanupWrites.CleanupAsync(session, origin, [.. artifacts], args.ToPayload(),
                    inline, cancellationToken).ConfigureAwait(false), session);
            case VerifiedScriptRequest.PackageTool:
                var packaged = await Task.Run(() => services.Knowledge.ResolveScript(args.String("id")!,
                    args.ObjectValue("params"), args.Bool("dryRun", false), session.Caller), cancellationToken).ConfigureAwait(false);
                if (packaged.Error is { } packageError)
                    return new(packageError);
                if (packaged.InspectUpgradeTargets)
                    return (await RunJobAsync(services.Slots.User, session, UpgradeTargetInspection.Tool, JobKind.Tool,
                        packaged.Payload, ReadToolDeadlines, JobResultReader.Client, progress, cancellationToken).ConfigureAwait(false)) with { Effect = "read" };
                if (packaged.InspectConfigurationSplit)
                    return (await RunJobAsync(services.Slots.User, session, ConfigurationSplitInspection.Tool, JobKind.Tool,
                        packaged.Payload, ReadToolDeadlines, JobResultReader.Client, progress, cancellationToken).ConfigureAwait(false)) with { Effect = "read" };
                if (packaged.Split is { } split)
                {
                    if (services.Writes is not { } packageWrites)
                        return new(ToolResult.Failure(ErrorCode.BridgeUnavailable, "The packaged write gate is unavailable."));
                    var report = await packageWrites.RunConfigurationSplitAsync(session, split,
                        args.ToPayload(), services.Options.InlineWindow, cancellationToken).ConfigureAwait(false);
                    return new(services.Cut.Apply(report, report.ToJson()["changeId"]?.GetValue<string>() ?? JobId.New().Value, session.Caller), Effect: "write");
                }
                if (packaged.Export is { } packagedExport)
                {
                    if (services.Writes is not { } packageWrites)
                        return new(ToolResult.Failure(ErrorCode.BridgeUnavailable, "The packaged write gate is unavailable."));
                    var openUpgrade = false;
                    if (packagedExport.AllowOpenUpgrade)
                    {
                        var route = await RunJobAsync(services.Slots.User, session, OpenPartVersionUpgrade.RouteTool, JobKind.Tool,
                            UpgradeTargetInspection.Bind(args.ObjectValue("params"), session.Caller), ReadToolDeadlines, JobResultReader.Bridge, progress,
                            cancellationToken, packagedExport.Scope.Targets,
                            new DurableJobAttribution(null, VerifiedScriptRequest.PackageTool)).ConfigureAwait(false);
                        if (!route.Final)
                            return new(ToolResult.Failure(ErrorCode.SwBusy, "The upgrade target is still being inspected. No write was started."));
                        var inspected = services.Slots.User.Scheduler.TakeResult(route.Job!);
                        if (!inspected.Ok)
                            return route;
                        if (inspected.ToJson()["openTarget"] is not JsonValue targetMode || !targetMode.TryGetValue(out openUpgrade))
                            return new(ToolResult.Failure(ErrorCode.PreflightFailed, "The worker did not establish ownership of the upgrade target."));
                    }
                    var report = await packageWrites.RunPackagedFileWriteAsync(session, packagedExport,
                        args.ToPayload(), services.Options.InlineWindow, cancellationToken, openUpgrade).ConfigureAwait(false);
                    return new(services.Cut.Apply(report, report.ToJson()["changeId"]?.GetValue<string>() ?? JobId.New().Value, session.Caller),
                        Effect: packagedExport.DryRun ? "read" : "write");
                }
                if (packaged.Write is { } binding)
                {
                    if (services.Writes is not { } packageWrites)
                        return new(ToolResult.Failure(ErrorCode.BridgeUnavailable, "The packaged write gate is unavailable."));
                    var report = await packageWrites.RunPackageAsync(session, binding, packaged.TimeoutMinutes,
                        args.ToPayload(), services.Options.InlineWindow, cancellationToken).ConfigureAwait(false);
                    return new(services.Cut.Apply(report, report.ToJson()["changeId"]?.GetValue<string>() ?? JobId.New().Value, session.Caller), Effect: "read");
                }
                return await RunJobAsync(services.Slots.User, session, request.Name, JobKind.Snippet, packaged.Payload,
                    new JobDeadlines(packaged.TimeoutMinutes * 60_000, ReadToolDeadlines.OpenMs), JobResultReader.Client, progress, cancellationToken,
                    packaged.ReadTargets).ConfigureAwait(false);
            case "sw_feature_tree":
            case "sw_references":
                var path = PathTranslator.TryToWindows(args.String("file")!, session.Caller, out var windowsPath, out _) ? windowsPath : null;
                return await RunJobAsync(services.Slots.User, session, request.Name, JobKind.Tool, args.ToPayload(), ReadToolDeadlines, JobResultReader.Client, progress,
                    cancellationToken, path is null ? [] : [path]).ConfigureAwait(false);
            case ToolCatalog.TestSleepTool:
                // The synthetic long job holds the worker on purpose; its deadline is its length plus the usual 30 s.
                var seconds = args.Int("seconds", 180);
                return await RunJobAsync(services.Slots.User, session, request.Name, JobKind.Tool, args.ToPayload(), new JobDeadlines((seconds + 30) * 1000, ReadToolDeadlines.OpenMs), JobResultReader.Client, progress, cancellationToken).ConfigureAwait(false);
            case ToolCatalog.TestJobTool:
                // SPEC/02 §7.3: run {kind: "test", tool: null, payload: {what, args}}, queued and deadlined as any job.
                var testTimeout = args.Int("timeoutSeconds", DefaultQueryTimeoutSeconds);
                var testSlot = services.Slots.User;
#if HOLD_OFF_PROBE
                if (args.String("what") == ToolCatalog.StudyVariantProbe)
                {
                    if (!SlotId.TryParse(args.String(ToolCatalog.SlotArgument), out var study) || !study.IsTest ||
                        services.Slots.Find(study) is not { } dedicated)
                        return new(ToolResult.Failure(ErrorCode.InvalidArgument, "studyVariantProbe requires a dedicated test slot."));
                    testSlot = dedicated;
                }
                else if (args.Has(ToolCatalog.SlotArgument))
                    return new(ToolResult.Failure(ErrorCode.InvalidArgument, "Only studyVariantProbe accepts a test job slot."));
#endif
                return await RunJobAsync(testSlot, session, request.Name, JobKind.Test, args.ToPayload("timeoutSeconds", ToolCatalog.SlotArgument),
                    new JobDeadlines(testTimeout * 1000, ReadToolDeadlines.OpenMs), JobResultReader.Client, progress, cancellationToken).ConfigureAwait(false);
            case "sw_changes_list":
                return await OffThread(() => ReadHistory(() => ListChanges(session, args.Int("limit", 10), args.Bool("includeReads", false))), session, cancellationToken).ConfigureAwait(false);
            case WriteAdmission.UndoTool:
            {
                if (args.String("route") == "undo")
                    return new(ToolResult.Failure(ErrorCode.InvalidArgument, "The supported restore route is backup."));
                var prior = args.String("changeId")!.Trim();
                if (!ChangeHistory.IsId(prior))
                    return new(ToolResult.Failure(ErrorCode.InvalidArgument, "A durable c_ change ID is required."));
                if (services.Writes is not { } writer)
                    return new(ToolResult.Failure(ErrorCode.BridgeUnavailable, "The confirmed STEP backup route is unavailable."));
                var restored = await writer.UndoAsync(session, prior, args.ToPayload(), services.Options.InlineWindow, cancellationToken).ConfigureAwait(false);
                return new(services.Cut.Apply(restored, restored.ToJson()["changeId"]?.GetValue<string>() ?? JobId.New().Value, session.Caller));
            }
            case "sw_change" when ReadReviews.IsId(args.String("id")!.Trim()):
                return await PollReadAsync(args.String("id")!.Trim(), args.Int("waitSeconds", 45), session, progress, cancellationToken).ConfigureAwait(false);
            case "sw_change" when ChangeHistory.IsId(args.String("id")!.Trim()):
                return await PollChangeAsync(args.String("id")!.Trim(), args.Int("waitSeconds", 45), session, cancellationToken).ConfigureAwait(false);
            case "sw_change" when services.ExtensionRouter is { } router && ExtensionRouter.IsCallId(args.String("id")!.Trim()):
            {
                var routeId = args.String("id")!.Trim();
                var result = await router.PollAsync(session, routeId, TimeSpan.FromSeconds(args.Int("waitSeconds", 45)),
                    progress, cancellationToken).ConfigureAwait(false);
                return new(result, Route: router.CallStatus(routeId, session.SessionId));
            }
            case "sw_change":
                return await ChangeAsync(args.String("id")!, args.Int("waitSeconds", 45), session, progress, cancellationToken).ConfigureAwait(false);
            case "sw_cancel":
                if (ReadReviews.IsId(args.String("id")!.Trim()))
                    return CancelRead(session, args.String("id")!.Trim());
                if (services.ExtensionRouter is { } extensionRouter && ExtensionRouter.IsCallId(args.String("id")!.Trim()))
                    return new(await extensionRouter.CancelAsync(session, args.String("id")!.Trim()).ConfigureAwait(false));
                if (args.String("id")!.Trim() is { } changeId && ChangeHistory.IsId(changeId) && services.Writes is { } writeAdmission)
                    return await OffThread(() => writeAdmission.Cancel(changeId, session.SessionId), session, cancellationToken).ConfigureAwait(false);
                return Cancel(session, args.String("id")!);
            case "kit_help":
                return await OffThread(() => services.KitHelp.Answer(args.String("name"), session.Caller, services.Knowledge.Package), session, cancellationToken).ConfigureAwait(false);
            case "db_search":
                return await OffThread(() => services.Knowledge.DbSearch(args.String("query"), args.Int("k", KnowledgeTools.DefaultK)), session, cancellationToken).ConfigureAwait(false);
            case "db_entry":
                return await OffThread(() => services.Knowledge.DbEntry(args.String("id"), args.String("section"), session.Caller), session, cancellationToken).ConfigureAwait(false);
            case "api_status":
                return await OffThread(() => services.Knowledge.ApiStatus(args.String("member")), session, cancellationToken).ConfigureAwait(false);
            case "gotchas_for":
                return await OffThread(() => services.Knowledge.GotchasFor(args.Strings("members"), args.String("topic"), args.String("language")), session, cancellationToken).ConfigureAwait(false);
            case "scripts_list":
                return await OffThread(services.Knowledge.ScriptsList, session, cancellationToken).ConfigureAwait(false);
            default:
                services.Log.Event("tool.unwired", request.Name);
                return new(ToolResult.Failure(ErrorCode.NotFound, $"The tool '{request.Name}' is listed but this bridge does not serve it."));
        }
    }

    private static Answer DescribeFailure(Answer answer, string target, string? revision)
    {
        if (answer.Result.Ok)
            return answer;
        var message = answer.Result.ToJson()["error"]?["message"]?.GetValue<string>() ?? "The worker could not identify the live document.";
        return answer with
        {
            Result = WriteAdmission.AddWriteDiagnostic(answer.Result, revision, "live-document-inspection", [target],
                "identity", message, "Identify the exact current live part by path or doc:Title and request a fresh documentRef."),
        };
    }

    // SPEC/11 §7: the unrestricted snippet. Extensions and service clients never run one (§5.2 item 6); an interactive session runs
    // one only under a mode that allows it, which the write gate checks before admission and again under the frozen mode.
    private async Task<Answer> RunUnrestrictedAsync(AgentSession session, ToolArguments args, TimeSpan inline,
        ExtensionInvocation? extension, CancellationToken cancellationToken)
    {
        var revision = services.Slots.User.Supervisor.Snapshot().Connection?.Revision;
        UnrestrictedArguments arguments;
        ChangeRequestBinding? binding;
        try
        {
            arguments = UnrestrictedArguments.Bind(args, session.Caller);
            binding = arguments.BindKey(args.String("requestKey"));
        }
        catch (Exception error) when (error is ArgumentException or PathFormatException)
        {
            return new(WriteAdmission.WriteDiagnostic(revision, UnrestrictedSnippetRequest.Route, [.. args.Strings("targets") ?? []], "request",
                error.Message, "Correct the request and resubmit.", code: ErrorCode.InvalidArgument));
        }
        if (extension is not null || session.ServiceDispatch is not null)
            return new(WriteAdmission.UnrestrictedCallerRefusal(revision, arguments.Targets, arguments.OutputFolder));
        if (services.Writes is not { } writes)
            return new(ToolResult.Failure(ErrorCode.PreflightFailed, "The write gate is unavailable."));
        return WriteAnswer(await writes.RunUnrestrictedAsync(session, arguments, binding, args.ToPayload(), inline, cancellationToken)
            .ConfigureAwait(false), session);
    }

    private Answer WriteAnswer(ToolResult result, AgentSession session) =>
        new(services.Cut.Apply(result, result.ToJson()["changeId"]?.GetValue<string>() ?? JobId.New().Value, session.Caller), Effect: "write");

    // Knowledge tools read files and SQLite synchronously: never on the transport's thread, and their
    // results get the same cap as every other (a call id names the file a cut writes).
    private async Task<Answer> OffThread(Func<ToolResult> answer, AgentSession session, CancellationToken cancellationToken)
    {
        var result = await Task.Run(answer, cancellationToken).ConfigureAwait(false);
        return new(services.Cut.Apply(result, JobId.New().Value, session.Caller));
    }

    // A job run to answer a client: its result is capped in Outcome. The bridge reads the whole result itself only for a
    // Bridge job, which it then takes with JobScheduler.TakeResult.
    private async Task<Answer> RunJobAsync(InstanceSlot slot, AgentSession session, string tool, JobKind kind, System.Text.Json.JsonElement payload, JobDeadlines deadlines,
        JobResultReader reader, IProgressSink? progress, CancellationToken cancellationToken, IReadOnlyList<string>? readPaths = null,
        DurableJobAttribution? durable = null)
    {
        var job = SubmitJob(slot, session, tool, kind, payload, deadlines, reader, readPaths, durable);
        var service = session.ServiceDispatch;
        using var serviceCancel = service?.Cancellation.Register(() => slot.Scheduler.CancelService(job.Id)) ?? default;
        var following = Follow(job, progress);
        await using (following.ConfigureAwait(false))
            await WaitAsync(job, service is null ? services.Options.InlineWindow : Timeout.InfiniteTimeSpan,
                untilDone: true, cancellationToken).ConfigureAwait(false);
        return Outcome(job, slot.Id, string.Create(CultureInfo.InvariantCulture, $" after {services.Options.InlineWindow.TotalSeconds:0} s"), jobTool: null);
    }

    private Job SubmitJob(InstanceSlot slot, AgentSession session, string tool, JobKind kind, System.Text.Json.JsonElement payload, JobDeadlines deadlines,
        JobResultReader reader, IReadOnlyList<string>? readPaths = null, DurableJobAttribution? durable = null)
    {
        var overlap = slot.Id == SlotId.User && (kind == JobKind.Query || readPaths is not null) && services.Changes is { } changes
            ? ReadWriteOverlap.Capture(changes, readPaths) : null;
        var service = session.ServiceDispatch;
        var jobRequest = new JobRequest(session.SessionId, tool, kind, payload, session.Caller, deadlines, reader, overlap,
            Service: service?.Attribution, Durable: durable, Origin: new(session.DisplayClient, (service?.SessionCaller ?? session.Caller).Kind));
        return service is null ? slot.Scheduler.Submit(jobRequest) :
            slot.Scheduler.Submit(jobRequest, service.JobId, null, beforeEnqueue: service.Track);
    }

    // SPEC/11 §6.1 item 7: an observed read in Ask runs once the user allows it in the tray, or at once under a session allowance. The
    // question waits in the read-pending ledger, never in the change history, so it holds no write slot; the agent polls sw_change
    // with the read id.
    private async Task<Answer> AskObservedReadAsync(AgentSession session, SnippetRequest snippet, System.Text.Json.JsonElement payload,
        int minutes, int admittedAt, IProgressSink? progress, CancellationToken cancellationToken)
    {
        if (services.ReadReviews is not { Gate.CanAsk: true } reads)
            return new(SafetyRefusals.WithRule(ToolResult.Failure(ErrorCode.PreflightFailed,
                "sw_run_snippet: an observed read needs the user's answer in the SW-Agent tray (the safety mode is Ask), and no tray is " +
                "available to ask. No read was started."), SafetyRules.ModeObservedRead), FrozenMode: SafetyMode.Ask);
        var slot = services.Slots.User;
        var caller = session.Caller.Kind == CallerPlatform.Wsl ? $"WSL · {session.Caller.Distro}" : "Windows";
        var targets = snippet.Targets.Count == 0 ? ["Target · the active document (no targets declared)"]
            : snippet.Targets.Select(target => "Target · " + target).ToArray();
        var waiver = new SafetyWaiver(SafetyRules.ModeObservedRead, [.. snippet.Targets.Take(SafetyWaiver.MaxTargets)],
            "SW-Agent records the open documents before and after the read and reports each difference as a finding; a change it cannot see in that record goes unreported.");
        var review = new OverrideReview(ReadReviews.Prefix + JobId.New().Value[JobId.Prefix.Length..], OverrideReviewKind.ObservedRead,
            $"{session.DisplayClient} · session {AgentSession.SessionRef(session.SessionId)}", caller, snippet.Purpose, [.. targets],
            [OverrideWaiver.From(waiver)],
            "Not needed: the read is read-only. SW-Agent puts back the hidden-document defaults and the working directory if the code changed them.",
            "Observed: SW-Agent compares the open documents before and after the read instead of verifying it, and reports any difference.",
            snippet.Code, null, OverrideReview.CodeHash(snippet.Code))
        {
#if DEBUG
            TestBinding = slot.Supervisor.Snapshot().Attached,
#endif
        };
        var read = reads.Start(session, review, admittedAt, () =>
        {
            var job = SubmitJob(slot, session, SnippetRequest.Tool, JobKind.Snippet, payload,
                new JobDeadlines(minutes * 60_000, ReadToolDeadlines.OpenMs), JobResultReader.Client, snippet.Targets);
            services.ObservedReads?.Track(job, session, snippet, SafetyMode.Ask, observed: true);
            return job;
        });
        if (read is null)
            return new(ToolResult.Failure(ErrorCode.SwBusy,
                "sw_run_snippet: too many observed reads already wait for the user's answer in the SW-Agent tray. No read was started; " +
                "poll the pending ones with sw_change first."), FrozenMode: SafetyMode.Ask);
        return await ReadAnswerAsync(read, services.Options.InlineWindow, progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Answer> PollReadAsync(string id, int waitSeconds, AgentSession session, IProgressSink? progress, CancellationToken cancellationToken)
    {
        if (services.ReadReviews?.Find(id) is not { } read)
            return new(ToolResult.Failure(ErrorCode.NotFound, $"No observed read has the id {id}: it never existed, finished more than an hour ago, " +
                "or SW-Agent restarted since it was asked."));
        if (read.Session.SessionId != session.SessionId)
            return new(ToolResult.Failure(ErrorCode.NotOwner, $"Observed read {id} belongs to another session."));
        return await ReadAnswerAsync(read, TimeSpan.FromSeconds(waitSeconds), progress, cancellationToken).ConfigureAwait(false);
    }

    // A pending read's answer: the result that ended it, its question still waiting, or its job's outcome under the read id.
    private async Task<Answer> ReadAnswerAsync(PendingRead read, TimeSpan wait, IProgressSink? progress, CancellationToken cancellationToken)
    {
        var started = services.Time.GetTimestamp();
        if (!read.Settled.IsCompleted)
        {
            try { await read.Settled.WaitAsync(wait, services.Time, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        if (read.Ended is { } ended)
            return new(ended.WithField("readId", JsonValue.Create(read.Id)!), FrozenMode: SafetyMode.Ask);
        if (read.Job is not { } job)
            return new(ToolResult.Success("The observed read is waiting for the user's answer in the SW-Agent tray. Tell the user, and poll " +
                $"sw_change(\"{read.Id}\") for the result.", ("pending", true), ("id", read.Id), ("stage", "confirming")), FrozenMode: SafetyMode.Ask);
        var remaining = wait - services.Time.GetElapsedTime(started);
        if (remaining > TimeSpan.Zero)
        {
            var following = Follow(job, progress);
            await using (following.ConfigureAwait(false))
                await WaitAsync(job, remaining, untilDone: true, cancellationToken).ConfigureAwait(false);
        }
        var answer = Outcome(job, SlotId.User, "", SnippetRequest.Tool);
        return answer with { Result = WithRead(answer.Result, read, job), FrozenMode = SafetyMode.Ask };
    }

    // The read job's result under the read id, its waiver recorded as the user's answer or the session's allowance (SPEC/11 §9).
    private static ToolResult WithRead(ToolResult result, PendingRead read, Job job) => result.Edit(body =>
    {
        body["readId"] = read.Id;
        if (body["id"] is JsonValue id && id.TryGetValue<string>(out var text) && text == job.Id.Value)
        {
            body["id"] = read.Id;
            body["jobId"] = job.Id.Value;
        }
        if (body["waivers"] is JsonArray waivers && read.Decision is { } decision)
            foreach (var waiver in waivers.OfType<JsonObject>())
                waiver["decision"] = decision;
    });

    private Answer CancelRead(AgentSession session, string id)
    {
        if (services.ReadReviews?.Find(id) is not { } read)
            return new(ToolResult.Failure(ErrorCode.NotFound, $"No observed read has the id {id}."));
        if (read.Session.SessionId != session.SessionId)
            return new(ToolResult.Failure(ErrorCode.NotOwner, $"Only the session that asked can cancel observed read {id}."));
        if (ReadReviews.CancelQuestion(read))
            return new(ToolResult.Success($"Cancelled observed read {id} before the user answered.", ("id", id)));
        return read.Job is { } job ? Cancel(session, job.Id.Value) with { FrozenMode = SafetyMode.Ask }
            : new(ToolResult.Failure(ErrorCode.InvalidArgument, $"Observed read {id} has already ended."));
    }

    private async Task<Answer> PollChangeAsync(string id, int waitSeconds, AgentSession session, CancellationToken cancellationToken)
    {
        try
        {
            var change = await Task.Run(async () =>
            {
                var wait = TimeSpan.FromSeconds(waitSeconds);
                return (services.Changes is { } changes
                    ? await changes.WaitAsync(id, wait, cancellationToken).ConfigureAwait(false) : null) ??
                    (services.StudyChanges is { } study
                    ? await study.WaitAsync(id, wait, cancellationToken).ConfigureAwait(false) : null);
            }, cancellationToken).ConfigureAwait(false);
            if (change is null)
                return new(ToolResult.Failure(ErrorCode.NotFound, $"No durable change has the id {id}."));
            if (change.Owner.Service is { SessionOwned: true } && change.Owner.SessionId != session.SessionId)
                return new(ToolResult.Failure(ErrorCode.NotOwner, $"Change {id} belongs to another session."));
            return new(services.Cut.Apply(change.Owner.Service is { SessionOwned: true }
                ? RenderServicePaths(change.ToResult(), session.Caller) : change.ToResult(), id, session.Caller), JobTool: change.Tool,
                Slot: change.Owner.Service?.StudyId is not null && change.Tool == ServiceProtocol.RebuildStudyVariant ? SlotId.Study : SlotId.User,
                ChangeId: change.Id, OriginSessionId: change.Owner.Service is { } service ? service.InitiatingSessionId : change.Owner.SessionId,
                Service: change.Owner.Service, FrozenMode: change.FrozenMode);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(HistoryUnavailable(error));
        }
    }

    private ToolResult ListChanges(AgentSession session, int limit, bool includeReads)
    {
        var writes = (services.Changes?.Recent(limit) ?? []).Concat(services.StudyChanges?.Recent(limit) ?? [])
            .Select(change => new ChangeListRow(change.Started,
                [change.Id, change.Owner.ToJson(), change.Tool, change.Summary, change.Started,
                    ChangeHistory.StageName(change.Stage), change.Outcome, change.UndoAvailable, ChangeInterruption(change),
                    change.Policy?.Mode, change.Policy?.Waivers.Length, change.FloorBreachCount],
                change.Extension is { } extension ? JobResults.DescribeExtension(extension) : null));
        ClientJobReceipt[] reads;
        try { reads = services.ServiceJobs?.RecentExtensionReads(session.SessionId, limit) ?? []; }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            services.Log.Event("extensions.readHistoryUnavailable", error.GetType().Name);
            reads = [];
        }
        // Observed reads are jobs, not changes (SPEC/11 §6.1 item 6): listed only when asked for, from their own history.
        var observed = includeReads ? (services.ObservedReads?.Recent(limit) ?? []).Select(ObservedReadRow) : [];
        var changes = writes.Concat(reads.Select(ExtensionReadRow)).Concat(observed).OrderByDescending(row => row.Started).Take(limit).ToArray();
        var extensions = changes.Any(row => row.Extension is not null);
        // mode and waivers (SPEC/11 §9 item 3) are null for a change recorded before safety modes and for an extension read;
        // floorBreaches counts an unrestricted snippet's breaches (§7.4): 0 for every other change, null for an extension read or
        // an observed read, which are not changes.
        string[] columns = ["id", "owner", "tool", "summary", "started", "stage", "outcome", "undoAvailable", "interruption", "mode", "waivers", "floorBreaches"];
        if (extensions)
            columns = [.. columns, "extension"];
        if (includeReads)
            columns = [.. columns, "read"];
        var noun = includeReads ? "changes and observed reads" : "changes";
        return ToolResult.List($"Found {changes.Length} recent {noun}.", columns,
            changes.Select(row => Cells(row, extensions, includeReads)));

        static JsonNode?[] Cells(ChangeListRow row, bool extension, bool read)
        {
            var cells = new List<JsonNode?>(row.Fields);
            if (extension)
                cells.Add(row.Extension);
            if (read)
                cells.Add(row.Read);
            return [.. cells];
        }
    }

    private static ChangeListRow ExtensionReadRow(ClientJobReceipt receipt)
    {
        var request = receipt.Request;
        var read = request.ExtensionRead!;
        var owner = new ChangeOwner(request.OwnerSessionId!, request.OwnerDisplayClient ?? request.ServiceName,
            new ServiceJobAttribution(request.ServiceName, request.OwnerSessionId, null, receipt.Id.Value) { SessionOwned = true });
        var outcome = receipt.Outcome?.Error?.ToWire() ?? (receipt.Outcome is null ? null : "ok");
        return new(read.Started,
            [receipt.Id.Value, owner.ToJson(), request.Operation, read.Summary, read.Started,
                receipt.Stage.ToWire(), outcome, false, null, null, null, null], read.Describe());
    }

    private static ChangeListRow ObservedReadRow(ObservedReadRecord read) => new(read.Started,
        [read.Id, new ChangeOwner(read.SessionId, read.Client).ToJson(), SnippetRequest.Tool, read.Purpose, read.Started,
            "done", read.Outcome, false, null, read.Mode, read.Waivers, null], null)
    {
        Read = read.Describe(),
    };

    private sealed record ChangeListRow(DateTimeOffset Started, JsonNode?[] Fields, JsonObject? Extension)
    {
        /// <summary>An observed read's own details (the <c>read</c> column); null for a change and an extension read.</summary>
        public JsonObject? Read { get; init; }
    }

    private static JsonObject? ChangeInterruption(ChangeRecord change)
    {
        if (change.Report is not { } report || report["requestedWriteCompleted"]?.GetValue<bool>() != false ||
            report["diagnostic"] is not JsonObject diagnostic || diagnostic["kind"]?.GetValue<string>() != "interruption")
            return null;
        return new JsonObject
        {
            ["requestedWriteCompleted"] = false,
            ["route"] = report["route"]?.DeepClone(),
            ["planHash"] = report["planHash"]?.DeepClone(),
            ["failureCode"] = diagnostic["originalFailure"]?["code"]?.DeepClone(),
            ["recoveryStage"] = diagnostic["recoveryStage"]?.DeepClone(),
        };
    }

    private ToolResult ReadHistory(Func<ToolResult> read)
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return HistoryUnavailable(error);
        }
    }

    private ToolResult HistoryUnavailable(Exception error)
    {
        services.Log.Event("changes.read_failed", error.Message);
        return ToolResult.Failure(ErrorCode.BridgeUnavailable, "The durable change history could not be read.");
    }

    private async Task<Answer> ChangeAsync(string id, int waitSeconds, AgentSession session, IProgressSink? progress, CancellationToken cancellationToken)
    {
        if (!JobId.TryParse(id.Trim(), out var jobId))
            return new(ToolResult.Failure(ErrorCode.InvalidArgument, $"'{id}' is not a call id (j_ followed by 26 characters, from a pending answer)."));
        if (services.Slots.FindJob(jobId) is not { } found)
            return await OffThread(() => PollRetainedExtensionRead(session, jobId), session, cancellationToken).ConfigureAwait(false);

        var job = found.Job;
        if (job.Request.Service is { SessionOwned: true } && job.Request.SessionId != session.SessionId)
            return new(ToolResult.Failure(ErrorCode.NotOwner, $"Call {jobId} belongs to another session."));
        var following = Follow(job, progress); // sw_change's long poll sends progress the same way (SPEC/02 §10.6)
        await using (following.ConfigureAwait(false))
            await WaitAsync(job, TimeSpan.FromSeconds(waitSeconds), untilDone: false, cancellationToken).ConfigureAwait(false);
        var answer = Outcome(job, found.Slot.Id, "", job.Request.Tool);
        var described = job.Request.Tool == AgentDocumentTools.Describe
            ? DescribeFailure(answer, job.Request.Payload.GetProperty("target").GetString()!, found.Slot.Supervisor.Snapshot().Connection?.Revision)
            : answer;
        return job.Request.Service is { SessionOwned: true }
            ? described with { Result = RenderServicePaths(described.Result, session.Caller) }
            : described;
    }

    private ToolResult PollRetainedExtensionRead(AgentSession session, JobId id)
    {
        try
        {
            if (services.ServiceJobs?.FindExtensionRead(session.SessionId, id) is { } receipt)
            {
                if (receipt.Outcome is { } outcome)
                    return services.Cut.Apply(RenderServicePaths(outcome, session.Caller), id.Value, session.Caller);
                var stage = receipt.Stage.ToWire();
                return ToolResult.Success($"Extension job {id} is {stage}. Poll sw_change for the result.",
                    ("pending", true), ("id", id.Value), ("stage", stage));
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            services.Log.Event("extensions.readHistoryUnavailable", error.GetType().Name);
        }
        return ToolResult.Failure(ErrorCode.NotFound, $"No call has the id {id}: it never existed, or finished more than an hour ago (SW-Agent may have restarted since it was started).");
    }

    private ToolResult RenderServicePaths(ToolResult result, CallerInfo caller)
    {
        if (caller.Kind == CallerPlatform.Windows)
            return result;

        // Render the protocol's known path fields and leave arbitrary query and snippet values alone.
        return result.Edit(body =>
        {
            Walk(body["observation"]);
            Walk(body["findings"]);
            Walk(body["document"]);
            Walk(body["retainedArtifacts"]);
            Walk(body["artifacts"]);
            Walk(body["outputs"]);
            Walk(body["checkpoint"]);
            Walk(body["undo"]);
            ConvertPath(body, "backupDir");
            ConvertPath(body, "path");
        });

        void Walk(JsonNode? node)
        {
            if (node is JsonArray list)
                foreach (var entry in list)
                    Walk(entry);
            if (node is not JsonObject obj)
                return;
            foreach (var field in obj.Select(pair => pair.Key).ToArray())
            {
                if (field is "path" or "source" or "destination" or "backupPath" or "checkpointPath")
                    ConvertPath(obj, field);
                else
                    Walk(obj[field]);
            }
        }

        void ConvertPath(JsonObject node, string field)
        {
            if (node[field] is not JsonValue value || !value.TryGetValue<string>(out var path) || !Path.IsPathFullyQualified(path))
                return;
            try { node[field] = PathTranslator.ToCaller(path, caller, services.Drives); }
            catch (PathFormatException) { /* Opaque identities and document titles keep their original text. */ }
        }
    }

    // MCP progress for a call that has a progress token; nothing to dispose of otherwise.
    private IAsyncDisposable Follow(Job job, IProgressSink? progress) =>
        progress is null ? NoProgress.Instance : new JobProgress(job, progress, services.Time, services.Options.ProgressKeepAlive);

    // The stage is read once: a job that finishes between two reads is never answered as pending
    // with stage "done".
    private Answer Outcome(Job job, SlotId slot, string after, string? jobTool)
    {
        var stage = job.Stage;
        var result = stage == JobStage.Done ? job.Result! : Pending(job, stage, $"Still {stage.ToWire()}{after}");
        if (job.Request.WriteOverlap is { } overlap)
            result = result.WithField("writeOverlap", overlap.ToJson());
        result = result.WithField(QueueJobReceipt.Field,
            job.Receipt(slot, null, services.Time.GetUtcNow(), pending: stage != JobStage.Done).ToJson());
        return new(services.Cut.Apply(result, job.WholeResultName, job.Request.Caller), job, Final: stage == JobStage.Done, JobTool: jobTool, Slot: slot);
    }

    private Answer Cancel(AgentSession session, string id)
    {
        if (!JobId.TryParse(id.Trim(), out var jobId))
            return new(ToolResult.Failure(ErrorCode.InvalidArgument, $"'{id}' is not a call id (j_ followed by 26 characters, from a pending answer)."));
        var result = services.Slots.Cancel(jobId, session.SessionId);
        var found = services.Slots.FindJob(jobId);
        if (result.Ok && found is { } owned)
            result = result.WithField(QueueJobReceipt.Field, owned.Job.Receipt(owned.Slot.Id, null, services.Time.GetUtcNow()).ToJson());
        return new(result, found?.Job, JobTool: found?.Job.Request.Tool, Slot: found?.Slot.Id);
    }

    // SPEC/02 §5.4: a held call's pending answer names the dialog that holds it.
    private static ToolResult Pending(Job job, JobStage stage, string still)
    {
        var result = PendingStage(job, stage, still);
        return job.RecentProgress is { Count: > 0 } progress
            ? result.WithField("log", new System.Text.Json.Nodes.JsonArray(progress.Select(line =>
                (System.Text.Json.Nodes.JsonNode?)line).ToArray()))
            : result;
    }

    private static ToolResult PendingStage(Job job, JobStage stage, string still)
    {
        if (stage == JobStage.WaitingForDialog && job.HeldDialog is { } dialog)
        {
            return ToolResult.Success(
                $"{still}: SolidWorks is showing “{dialog.Title}” and the call waits for the user's answer (SW-Agent never answers it); tell the user, then poll sw_change(\"{job.Id}\") for the result.",
                ("pending", true),
                ("id", job.Id.Value),
                ("stage", stage.ToWire()),
                ("dialog", new System.Text.Json.Nodes.JsonObject { ["title"] = dialog.Title, ["text"] = dialog.Text }));
        }
        return ToolResult.Success(
            $"{still}: poll sw_change(\"{job.Id}\") for the result.",
            ("pending", true),
            ("id", job.Id.Value),
            ("stage", stage.ToWire()));
    }

    // Waits until the job is done (untilDone) or changes stage, or the time is up.
    private static async Task WaitAsync(Job job, TimeSpan timeout, bool untilDone, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            do
            {
                if (job.IsDone)
                    return;
                await job.ChangedAsync().WaitAsync(limit.Token).ConfigureAwait(false);
            }
            while (untilDone);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // the time is up
        }
    }

    private void Log(AgentSession session, string tool, BridgeObservations.CallStart? started, Answer answer, int characters, long clock,
        Func<IReadOnlyList<string>, int>? deliver = null)
    {
        if (started is null && services.Timing is null)
            return;
        var fields = answer.Result.ToJson();
        var outcome = answer.Result.Ok
            ? (fields["pending"] is not null ? "pending" : "ok")
            : answer.Result.Error!.Value.ToWire();
        var job = answer.Job;
        var final = answer.Final && job is not null;
        var timing = final && job?.Request.Durable is null ? job!.TakeObservationTiming() : null;
        var changeId = fields[outcome == "pending" ? "id" : "changeId"] is JsonValue id &&
            id.TryGetValue<string>(out var key) && ChangeHistory.IsId(key) ? key : null;
        var elapsed = services.Time.GetElapsedTime(started?.Stamp ?? clock);
        var end = services.Time.GetUtcNow();
        var service = answer.Service is { } attribution
            ? new MonitorService(attribution.ClientName, attribution.StudyId, attribution.MonitorInitiator, attribution.BridgeJobId, attribution.Extension)
            : answer.Route is { } route ? new MonitorService(route.ExtensionId, null, route.SessionLabel, route.Id, route.ExtensionId) : null;
        var call = new MonitorCall(
            started?.StartedAt ?? end - elapsed, end,
            session.SessionId,
            session.MonitorLabel,
            answer.CatalogTool || services.Catalog.Find(tool, services.Grants?.DeveloperEnabled == true) is not null ? AgentSession.SafeLabel(tool) : "(unknown tool)",
            outcome,
            (long)elapsed.TotalMilliseconds,
            characters,
            service?.JobId ?? job?.Id.Value ?? answer.ChangeId ?? changeId,
            answer.JobTool ?? answer.Route?.Tool,
            answer.Slot?.Value ?? (changeId is null ? null : SlotId.User.Value),
            job?.DispatchedAt is not null || final ? (long)job!.QueueWait.TotalMilliseconds : null,
            timing?.CompileMs, timing?.RunMs, timing?.SerialiseMs, timing?.TotalMs,
            EstimatedTokens: (characters + 3) / 4, Service: service, SlowMember: timing?.SlowMember, SlowMemberMs: timing?.SlowMemberMs,
            JobSessionId: job?.Request.SessionId ?? (answer.ChangeId is not null ? answer.OriginSessionId :
                changeId is not null ? session.SessionId : null), ChangeId: answer.ChangeId ?? changeId,
            Route: timing?.Route, Phases: timing?.Phases, Calls: timing?.Calls,
            OpenDocuments: timing?.OpenDocuments);
        if (started is not null)
            services.Observations!.FinishCall(started, call, answer.Effect ??
                (job?.Request.Kind is JobKind.Query or JobKind.Snippet ||
                    tool is "sw_feature_tree" or "sw_references" ? "read" : null),
                answer.Result.OriginalCharacters ?? (characters > 0 ? characters : null), services.ObserveCompletion, deliver);
        else
            services.Timing!.Write(call);
    }

    private sealed record Answer(ToolResult Result, Job? Job = null, bool Final = false, string? JobTool = null, SlotId? Slot = null,
        string? Effect = null, string? ChangeId = null, string? OriginSessionId = null, ServiceJobAttribution? Service = null,
        ExtensionRouteStatus? Route = null, bool CatalogTool = false, SafetyMode? FrozenMode = null);

    private sealed class NoProgress : IAsyncDisposable
    {
        public static NoProgress Instance { get; } = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
