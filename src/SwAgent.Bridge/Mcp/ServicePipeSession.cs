using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Timing;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

/// <summary>Serves only the CAD operations negotiated for the app connection.</summary>
/// <remarks>A job's reply always fits one service frame (issue #18).</remarks>
internal sealed class ServicePipeSession(ClientJobLedger ledger, JobScheduler scheduler, ChangeHistory changes,
    WriteAdmission writes, StudyVariantAdmission studyVariants, ResultCut cut, IBridgeLog log, Action called, BridgeObservations? observations = null,
    TimeProvider? time = null, UpdateAdmission? updateAdmission = null, ToolDispatcher? dispatcher = null, ServiceGrants? grants = null,
    string? dataRoot = null, ExtensionServiceAuthority? extensionAuthority = null,
    int currentExtensionApi = ExtensionJobs.CurrentExtensionApi)
{
    private static readonly JsonElement OpenDocumentsQuery = JsonElement.Parse("""{"code":"OpenDocuments()"}""");

    private static readonly string[] SupportedOperations = [ServiceProtocol.ListOpenDocuments, ServiceProtocol.ExportOpenPartStep,
        ServiceProtocol.CaptureStudy, ServiceProtocol.RebuildStudyVariant];

    private static readonly Dictionary<string, string> DelegatedTools = new(StringComparer.Ordinal)
    {
        [ServiceProtocol.RunQuery] = "sw_query",
        [ServiceProtocol.RunSnippet] = SnippetRequest.Tool,
        [ServiceProtocol.DescribeDocument] = AgentWriteArguments.DescribeTool,
        [ServiceProtocol.CleanupChange] = AgentWriteArguments.CleanupTool,
        [ServiceProtocol.RunExtensionJob] = SnippetRequest.Tool,
    };
    private static readonly ToolCatalog SharedTools = ToolCatalog.Shared();

    internal static ServiceClientAgreement? Negotiate(ServiceClientRegistration registration)
    {
        if (registration.Versions.Contains(ServiceProtocol.DelegatedVersion))
        {
            var delegated = SupportedOperations.Concat(DelegatedTools.Keys)
                .Intersect(registration.Operations, StringComparer.Ordinal).ToArray();
            if (delegated.Length != 0)
                return new ServiceClientAgreement(ServiceProtocol.DelegatedVersion, delegated);
        }
        if (!registration.Versions.Contains(ServiceProtocol.Version))
            return null;
        var operations = SupportedOperations.Intersect(registration.Operations, StringComparer.Ordinal).ToArray();
        return operations.Length == 0 ? null : new ServiceClientAgreement(ServiceProtocol.Version, operations);
    }

    public async Task ServeAsync(AgentHello hello, ServiceClientAgreement agreement, Stream pipe, CancellationToken cancellationToken)
    {
        var registration = hello.Service!;
        var connection = Guid.NewGuid();
        ExtensionServiceLaunch? launch = null;
        if (registration.LaunchToken is { } token)
        {
            if (agreement.Version != ServiceProtocol.DelegatedVersion ||
                extensionAuthority?.Connect(connection, registration.Name, token) is not { } authenticated)
            {
                await WriteHelloAsync(pipe, new HelloReply(false, "The extension launch credentials were refused."), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            launch = authenticated;
        }
        // Both components are unambiguous, and the stable owner key stays out of user-facing data.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            registration.Name + ":" + registration.OwnerToken.ToUpperInvariant() +
            (launch is null ? "" : ":extension"))));
        var client = new ServiceClient(registration.Name, key, agreement, connection, launch?.Extension);
        if (agreement.Version == ServiceProtocol.DelegatedVersion)
            grants?.Connect(client.Connection, client.Name);
        log.Event("service.open", $"{client.Name} protocol={agreement.Version}");
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, launch?.Stopping ?? CancellationToken.None);
            if (!await WriteHelloAsync(pipe, new HelloReply(true, Service: agreement), lifetime.Token).ConfigureAwait(false))
                return;
            using var stop = lifetime.Token.Register(static state => ((Stream)state!).Dispose(), pipe);
            await using var channel = new FramedChannel(pipe, leaveOpen: true, ServiceProtocol.MaxFrameBytes);
            while (await channel.ReceiveAsync(lifetime.Token).ConfigureAwait(false) is { } message)
            {
                var start = observations?.BeginCall(null);
                var reply = Dispatch(client, message);
                var text = reply.ToJsonString();
                if (start is not null)
                    ObserveReply(client, message, start, reply, text.Length);
                using var replyLimit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                replyLimit.CancelAfter(AgentPipeServer.HelloTimeout);
                using var closeOnTimeout = replyLimit.Token.Register(static state => ((Stream)state!).Dispose(), pipe);
                var response = new ServiceReplyMessage(JsonElement.Parse(text));
                await channel.SendAsync(response, replyLimit.Token).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // A failed service connection must not stop the pipe server.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!cancellationToken.IsCancellationRequested)
                log.Event("service.disconnected", $"{client.Name}: {ex.GetType().Name}");
        }
        finally
        {
            if (agreement.Version == ServiceProtocol.DelegatedVersion)
                grants?.Disconnect(client.Connection);
            launch?.Disconnect(connection);
            log.Event("service.closed", client.Name);
        }
    }

    private async Task<bool> WriteHelloAsync(Stream pipe, HelloReply reply, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(AgentPipeServer.HelloTimeout);
            await HelloLine.WriteAsync(pipe, reply, limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        {
            log.Event("service.lostAtHello", error.GetType().Name);
            return false;
        }
    }

    private void ObserveReply(ServiceClient client, IpcMessage message, BridgeObservations.CallStart start, ToolResult reply, int characters)
    {
        var fields = reply.ToJson();
        var operation = fields["operation"]?.GetValue<string>() ?? (message as ServiceSubmitMessage)?.Operation;
        var operationTool = operation is null ? null : DelegatedTools.GetValueOrDefault(operation, operation);
        var tool = message switch
        {
            ServiceSubmitMessage => operationTool ?? "serviceSubmit",
            ServicePollMessage => "servicePoll",
            ServiceCancelMessage => "serviceCancel",
            _ => "serviceRequest",
        };
        var jobId = fields["id"]?.GetValue<string>();
        var request = JobId.TryParse(jobId, out var id) ? ledger.FindRequest(client.OwnerKey, id) : null;
        var session = request?.OwnerSessionId ?? fields["initiatingSessionId"]?.GetValue<string>();
        var service = new MonitorService(client.Name, fields["studyId"]?.GetValue<string>(),
            request?.OwnerSessionId is { } owner ? AgentSession.SessionRef(owner) : session, jobId, client.ExtensionId ?? request?.ExtensionRead?.Id);
        var outcome = reply.Error?.ToWire() ?? (fields["state"]?.GetValue<string>() switch
        {
            "done" => fields["outcome"]?["error"]?["code"]?.GetValue<string>() ?? "ok",
            not null => "pending",
            _ => "ok",
        });
        var clock = time ?? TimeProvider.System;
        var label = fields["sessionLabel"]?.GetValue<string>() ??
            observations!.State.Sessions.FirstOrDefault(known => known.SessionId == session)?.Label;
        observations!.FinishCall(start, new MonitorCall(start.StartedAt, clock.GetUtcNow(), session, label, tool, outcome,
            (long)clock.GetElapsedTime(start.Stamp).TotalMilliseconds, characters, jobId,
            message is ServicePollMessage ? operationTool : null, fields["slot"]?.GetValue<string>(),
            EstimatedTokens: (characters + 3) / 4, Service: service, JobSessionId: session,
            ChangeId: fields["changeId"]?.GetValue<string>()));
    }

    private ToolResult Dispatch(ServiceClient client, IpcMessage message)
    {
        called();
        try
        {
            return message switch
            {
                ServiceSubmitMessage request => Submit(client, request),
                ServicePollMessage request => ledger.Find(client.OwnerKey, request.JobId) is { } job
                    ? Receipt(job)
                    : ToolResult.Failure(ErrorCode.NotFound, "No service job with that ID belongs to this client."),
                ServiceCancelMessage request => ledger.Cancel(client.OwnerKey, request.JobId, scheduler, writes),
                _ => ToolResult.Failure(ErrorCode.InvalidArgument, "Expected a service submit, poll, or cancel request."),
            };
        }
        catch (ClientRequestConflictException)
        {
            return ToolResult.Failure(ErrorCode.InvalidArgument, "This request key has already been used for different input.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            log.Event("service.ledgerUnavailable", $"{client.Name}: {ex.GetType().Name}");
            return ToolResult.Failure(ErrorCode.BridgeUnavailable, "The bridge could not access its service job records.");
        }
    }

    private ToolResult Submit(ServiceClient client, ServiceSubmitMessage message)
    {
        if (!client.Agreement.Operations.Contains(message.Operation, StringComparer.Ordinal))
            return ToolResult.Failure(ErrorCode.InvalidArgument, "The operation was not negotiated for this connection.");

        if (grants?.ContainsGrant(message) == true)
            return ToolResult.Failure(ErrorCode.InvalidArgument, "Supply service grants only in the submit frame's grant field.");

        if (DelegatedTools.TryGetValue(message.Operation, out var tool))
            return SubmitDelegated(client, message, tool);
        if (client.ExtensionId is not null)
            return ToolResult.Failure(ErrorCode.InvalidArgument, "Launched extensions must use operations that accept a routed grant.");
        if (message.Grant is not null)
            return ToolResult.Failure(ErrorCode.InvalidArgument, "This operation does not accept a service grant.");

        // The update reservation must precede durable allocation of the request key.
        using var admission = updateAdmission?.Enter();
        if (updateAdmission is not null && admission is null)
            return ToolResult.Failure(ErrorCode.BridgeUnavailable, "SW-Agent is restarting to install an update. Retry this request after it reconnects.");

        var slot = message.Operation == ServiceProtocol.RebuildStudyVariant ? SlotId.Study : SlotId.User;
        var request = new ClientJobRequest(client.OwnerKey, message.RequestKey, message.Operation, message.Input,
            slot, message.InitiatingSessionId, message.StudyId, client.Name);
        return message.Operation switch
        {
            ServiceProtocol.ListOpenDocuments => SubmitRead(request),
            ServiceProtocol.ExportOpenPartStep => SubmitExport(request),
            ServiceProtocol.CaptureStudy => SubmitCapture(request),
            ServiceProtocol.RebuildStudyVariant => SubmitVariant(request),
            _ => ToolResult.Failure(ErrorCode.InvalidArgument, "The service operation is unavailable."),
        };
    }

    private ToolResult SubmitDelegated(ServiceClient client, ServiceSubmitMessage message, string tool)
    {
        if (grants is null || dispatcher is null)
            return ToolResult.Failure(ErrorCode.BridgeUnavailable, "Generic service jobs are unavailable.");

        var request = new ClientJobRequest(client.OwnerKey, message.RequestKey, message.Operation, message.Input,
            SlotId.User, null, null, client.Name, Delegated: true);
        if (ledger.Replay(request) is { } replay)
            return Receipt(replay);
        if (client.ExtensionId is not null && message.Grant is null)
            return ToolResult.Failure(ErrorCode.InvalidArgument, "This operation requires the grant injected for the routed call.");
        if (message.StudyId is not null)
            return ToolResult.Failure(ErrorCode.InvalidArgument, "Generic service jobs run on the user slot and do not accept studyId.");

        var isExtension = message.Operation == ServiceProtocol.RunExtensionJob;
        var input = message.Input;
        ExtensionInvocation? invocation = null;
        if (isExtension)
        {
            if (message.Grant is not { } extensionGrant)
                return ToolResult.Failure(ErrorCode.InvalidArgument, "This operation requires a service grant.");
            var requested = input.TryGetProperty("effects", out var effect) && effect.ValueKind == JsonValueKind.String
                ? effect.GetString()! : "read-only";
            var authorized = grants.Authorize(extensionGrant, client.Name, client.OwnerKey, client.Connection, requested,
                requireRouted: client.ExtensionId is not null);
            if (authorized.Error is { } extensionRefusal)
                return extensionRefusal;
            if (dataRoot is null)
                return ToolResult.Failure(ErrorCode.BridgeUnavailable, "Extension job resolution is unavailable.");
            try { (input, invocation) = ExtensionJobs.Prepare(input, dataRoot, client.Name, client.ExtensionId, grants.DeveloperEnabled, currentExtensionApi); }
            catch (ExtensionUnavailableException error) { return ToolResult.Failure(error.Code, error.Message); }
            catch (ArgumentException error) { return ToolResult.Failure(ErrorCode.InvalidArgument, error.Message); }
        }

        Dictionary<string, JsonElement> arguments = new(StringComparer.Ordinal);
        foreach (var property in input.EnumerateObject())
            if (!arguments.TryAdd(property.Name, property.Value))
                return ToolResult.Failure(ErrorCode.InvalidArgument, "The service input contains a duplicate argument.");
        if (arguments.ContainsKey("requestKey"))
            return ToolResult.Failure(ErrorCode.InvalidArgument, "Supply requestKey on the service submit frame.");
        ToolArguments bound;
        try { bound = ToolArguments.Bind(SharedTools.Find(tool)!, arguments); }
        catch (ToolArgumentException error) { return ToolResult.Failure(ErrorCode.InvalidArgument, error.Message); }

        var effects = message.Operation switch
        {
            ServiceProtocol.RunSnippet or ServiceProtocol.RunExtensionJob => bound.String("effects")!,
            ServiceProtocol.CleanupChange => "edits-open-document",
            _ => "read-only",
        };
        using var admission = updateAdmission?.Enter();
        if (updateAdmission is not null && admission is null)
            return ToolResult.Failure(ErrorCode.BridgeUnavailable, "SW-Agent is restarting to install an update. Retry this request after it reconnects.");

        AgentSession? owner = null;
        var call = new CallToolRequestParams { Name = tool, Arguments = arguments };
        var (receipt, admissionError) = ledger.SubmitDelegated(request, effects != "read-only", Authorize, Dispatch);
        return admissionError ?? Receipt(receipt!);

        (ClientJobRequest Request, ToolResult? Error) Authorize(JobId id)
        {
            // Reserve the authority and register cancellation with the routed call together.
            // The ledger serializes idempotent replay; it persists and dispatches after this lock is released.
            lock (grants.AdmissionGate)
            {
                if (invocation is { Development: true } && !grants.DeveloperEnabled)
                    return (request, ToolResult.Failure(ErrorCode.ExtensionDisabled, "Enable Developer extensions in the tray to use development copies."));
                if (message.Grant is { } token)
                {
                    var authorized = grants.Authorize(token, client.Name, client.OwnerKey, client.Connection, effects,
                        requireRouted: client.ExtensionId is not null);
                    if (authorized.Error is { } refusal)
                        return (request, refusal);
                    owner = authorized.Session;
                    grants.Track(token, new(() => ledger.Find(client.OwnerKey, id),
                        () => ledger.Cancel(client.OwnerKey, id, scheduler, writes)));
                }
                else if (message.Operation is ServiceProtocol.DescribeDocument or ServiceProtocol.CleanupChange ||
                    effects != "read-only" || bound.Has("newDocument"))
                    return (request, ToolResult.Failure(ErrorCode.InvalidArgument, "This operation requires a service grant."));
            }

            return (request with
            {
                OwnerSessionId = owner?.SessionId,
                OwnerDisplayClient = owner?.DisplayClient,
                ExtensionRead = invocation is not null && effects == "read-only" && owner is not null
                    ? new(invocation.Id, invocation.Version, invocation.Digest, invocation.Entry, invocation.Development,
                        AgentSession.SafeLabel(bound.String("purpose")), (time ?? TimeProvider.System).GetUtcNow())
                    : null,
            }, null);
        }

        Task<ToolResult> Dispatch(JobId id, string? changeId, Action<Job> track, CancellationToken cancellation)
        {
            var session = owner is null ? new AgentSession("service:" + id.Value, CallerInfo.Windows, "", client.Name) :
                owner with { Caller = CallerInfo.Windows };
            return dispatcher.DispatchServiceAsync(session with
            {
                ServiceDispatch = new(id, changeId, client.Name, owner?.SessionId, owner?.Caller ?? CallerInfo.Windows, track, cancellation)
                    { Extension = invocation?.Id ?? client.ExtensionId },
            }, call, bound, invocation);
        }
    }

    private ToolResult SubmitRead(ClientJobRequest request)
    {
        if (request.Input.EnumerateObject().MoveNext())
            return ToolResult.Failure(ErrorCode.InvalidArgument, "listOpenDocuments takes an empty input object.");
        return Receipt(ledger.Submit(request, (id, onCompleted) =>
        {
            var overlap = ReadWriteOverlap.Capture(changes, readPaths: null);
            // Keep document paths consistent across service reconnects.
            var job = new JobRequest(request.ServiceName, request.Operation, JobKind.Query, OpenDocumentsQuery, CallerInfo.Windows,
                ToolDispatcher.ReadToolDeadlines, JobResultReader.Client, overlap,
                Service: new ServiceJobAttribution(request.ServiceName, request.InitiatingSessionId, request.StudyId));
            return scheduler.Submit(job, id, result => onCompleted(overlap is null
                ? result
                : result.WithField("writeOverlap", overlap.ToJson())), completionReceiptSlot: request.Slot);
        }));
    }

    private ToolResult SubmitExport(ClientJobRequest request)
    {
        WritePreflightRequest scope;
        JsonElement snippet;
        try
        {
            if (request.Input.EnumerateObject().Count() != 3)
                return ToolResult.Failure(ErrorCode.InvalidArgument, "exportOpenPartStep requires exactly source, outputFolder, and fileName.");

            var source = RequiredText(request, "source", 32_767);
            var folder = RequiredText(request, "outputFolder", 32_767);
            var fileName = RequiredText(request, "fileName", 255);
            var fixedSnippet = new JsonObject
            {
                ["purpose"] = "Export the live SolidWorks part to STEP for the requesting service.",
                ["effects"] = "writes-new-files",
                ["code"] = ClosedStepPlan.SupportedCode,
                ["targets"] = new JsonArray(JsonValue.Create(source)),
                ["outputFolder"] = folder,
                ["params"] = new JsonObject { ["fileName"] = fileName },
            };
            snippet = JsonElement.Parse(fixedSnippet.ToJsonString(ResultJson.Options));
            scope = WritePreflightRequest.FromSnippet(snippet, CallerInfo.Windows);
        }
        catch (ArgumentException ex)
        {
            return ToolResult.Failure(ErrorCode.InvalidArgument, ex.Message);
        }

        return Receipt(ledger.SubmitWrite(request, (id, change) => writes.StartServiceExport(id, change, request, scope, snippet)));
    }

    private ToolResult SubmitCapture(ClientJobRequest request)
    {
        try
        {
            var hasAuthorization = request.Input.TryGetProperty("authorizeVariants", out var authorization);
            if (request.StudyId is null || request.Input.EnumerateObject().Count() != (hasAuthorization ? 3 : 2) ||
                (hasAuthorization && authorization.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                return ToolResult.Failure(ErrorCode.InvalidArgument,
                    "captureStudy requires studyId, source, runFolder, and accepts an optional authorizeVariants boolean.");
            var source = RequiredText(request, "source", 32_767);
            var runFolder = RequiredText(request, "runFolder", 32_767);
            StudyCapturePreflightRequest.ValidatePaths(source, runFolder);
            return Receipt(ledger.SubmitWrite(request, (id, change) => writes.StartServiceCapture(id, change, request, source, runFolder,
                authorizeVariants: authorization.ValueKind == JsonValueKind.True)));
        }
        catch (ArgumentException ex)
        {
            return ToolResult.Failure(ErrorCode.InvalidArgument, ex.Message);
        }
    }

    private ToolResult SubmitVariant(ClientJobRequest request)
    {
        if (request.StudyId is null)
            return ToolResult.Failure(ErrorCode.InvalidArgument, "rebuildStudyVariant requires a studyId.");
        try
        {
            var input = StudyVariantInput.Parse(request.Input);
            return Receipt(ledger.SubmitStudy(request, (id, change, cancel) => studyVariants.RunAsync(request, input, id, change, cancel)));
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            return ToolResult.Failure(ErrorCode.InvalidArgument, error.Message);
        }
    }

    private static string RequiredText(ClientJobRequest request, string name, int limit)
    {
        if (request.Input.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String &&
            property.GetString() is { } value && value.Length <= limit && !string.IsNullOrWhiteSpace(value))
            return value;
        throw new ArgumentException($"{request.Operation} requires a nonempty {name} string of at most {limit} characters.");
    }

    // A job's reply. The outcome is what the job recorded: a write's or study's report as its change record keeps it (within the
    // result cap, bulk in the job's results file), a read's result as the scheduler capped it. The reply must also fit one service
    // frame: past that the outcome loses its bulk, then the tail of its receipt lists, then all but its identity (issue #18).
    internal ToolResult Receipt(ClientJobReceipt job)
    {
        var outcome = job.Outcome is { } whole
            ? cut.FitWithin(whole, job.Id.Value, CallerInfo.Windows, candidate => FrameBytes(Reply(job, candidate)) <= ServiceProtocol.MaxFrameBytes,
                string.Create(CultureInfo.InvariantCulture, $"{ServiceProtocol.MaxFrameBytes}-byte service frame"))
            : null;
        return Reply(job, outcome);
    }

    private static ToolResult Reply(ClientJobReceipt job, ToolResult? outcome)
    {
        var request = job.Request;
        var result = ToolResult.Success("Service job recorded.",
            ("id", job.Id.Value),
            ("state", job.Stage == JobStage.Done ? job.Stage.ToWire() : job.ChangeStage ?? job.Stage.ToWire()),
            ("changeId", job.ChangeId),
            ("operation", request.Operation),
            ("requestKey", request.RequestKey),
            ("slot", request.Slot.ToString()),
            ("client", request.ServiceName),
            ("initiatingSessionId", request.Delegated ? null : request.InitiatingSessionId),
            ("studyId", request.StudyId),
            ("progress", job.Progress),
            ("outcome", outcome?.ToJson()));
        if (request.OwnerSessionId is { } owner)
            result = result.WithField("sessionLabel", JsonValue.Create(AgentSession.SessionRef(owner))!)
                .WithField("sessionClient", JsonValue.Create(request.OwnerDisplayClient)!);
        var queueReceipt = job.QueueReceipt ?? job.Outcome?.ToJson()[QueueJobReceipt.Field]?.DeepClone().AsObject();
        return queueReceipt is null ? result : result.WithField(QueueJobReceipt.Field, queueReceipt);
    }

    // The reply's size on the pipe, as the channel writes it.
    private static int FrameBytes(ToolResult reply) =>
        IpcSerializer.Serialize(new ServiceReplyMessage(JsonElement.Parse(reply.ToJsonString()))).Length;

    private sealed record ServiceClient(string Name, string OwnerKey, ServiceClientAgreement Agreement, Guid Connection, string? ExtensionId);
}
