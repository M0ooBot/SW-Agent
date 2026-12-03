using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using SwAgent.Bridge.Jobs;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

internal sealed class ExtensionRouter : IAsyncDisposable
{
    private static readonly TimeSpan MaxInlineWindow = TimeSpan.FromSeconds(19);
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ExtensionRoutedCall> _calls = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _root;
    private readonly string _pipe;
    private readonly ServiceGrants _grants;
    private readonly ExtensionServiceAuthority _authority;
    private readonly ResultCut _cut;
    private readonly IPathSystem? _drives;
    private readonly TimeProvider _time;
    private readonly TimeSpan _inlineWindow;
    private readonly bool _elevated;
    private readonly IBridgeLog _log;
    private readonly int _currentApi;
    private readonly FileSystemWatcher _registry;
    private readonly Task _sweep;

    internal ExtensionRouter(string root, string pipe, ServiceGrants grants, ExtensionServiceAuthority authority,
        ResultCut cut, IPathSystem? drives, IBridgeLog log, TimeProvider time, TimeSpan inlineWindow, bool elevated = false, int currentExtensionApi = ExtensionJobs.CurrentExtensionApi)
    {
        _root = root;
        _pipe = pipe;
        _grants = grants;
        _authority = authority;
        _cut = cut;
        _drives = drives;
        _log = log;
        _currentApi = currentExtensionApi;
        _time = time;
        // Keep transport and serialization time inside the 20-second client deadline.
        _inlineWindow = inlineWindow < MaxInlineWindow ? inlineWindow : MaxInlineWindow;
        _elevated = elevated;
        var directory = Path.Combine(root, "extensions");
        Directory.CreateDirectory(directory);
        _registry = new FileSystemWatcher(directory)
        {
            Filters = { "installed.json", "faults.json" },
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
        };
        _registry.Changed += RegistryChanged;
        _registry.Created += RegistryChanged;
        _registry.Deleted += RegistryChanged;
        _registry.Renamed += RegistryChanged;
        _registry.EnableRaisingEvents = true;
        _sweep = SweepAsync();
    }

    internal event Action<string>? Notice;
    internal event Action? ActiveCallsChanged;

    internal async Task<ToolResult?> OpenAsync(string id, CancellationToken cancellationToken)
    {
        if (!ExtensionInvocation.IsId(id))
            return ToolResult.Failure(ErrorCode.InvalidArgument, "Invalid extension id.");
        var slot = GetSlot(id);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await slot.Admission.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            await GetFrontendAsync(slot, Resolve(id)).ConfigureAwait(false);
            slot.LastUse = _time.GetUtcNow();
            return null;
        }
        catch (ExtensionUnavailableException error)
        {
            return ToolResult.Failure(error.Code, error.Message);
        }
        finally
        {
            slot.Admission.Release();
        }
    }

    internal Task<ToolResult> CallAsync(AgentSession session, string id, string tool, JsonElement arguments,
        CancellationToken cancellationToken, IProgressSink? progress = null, InstalledExtension? openedPackage = null,
        Action<ExtensionRouteStatus>? started = null)
    {
        if (!ExtensionInvocation.IsId(id))
            return Task.FromResult(ToolResult.Failure(ErrorCode.InvalidArgument, "Invalid extension id."));
        var call = new ExtensionRoutedCall(session, id, AgentSession.SafeLabel(tool), _time);
        _calls[call.Id] = call;
        started?.Invoke(call.Status());
        arguments = arguments.ValueKind == JsonValueKind.Undefined ? arguments : arguments.Clone();
        var waiting = call.WaitAsync(_inlineWindow, progress, cancellationToken, cancelOnDisconnect: true);
        _ = Task.Run(() => RunAsync(GetSlot(id), id, tool, arguments, call, openedPackage));
        ActiveCallsChanged?.Invoke();
        return waiting;
    }

    internal IReadOnlyList<ExtensionRouteStatus> ActiveCalls() =>
        [.. _calls.Values.Where(call => !call.Finished.Task.IsCompleted).Select(call => call.Status()).Where(status => status.Stage != "done")];

    internal ExtensionRouteStatus? CallStatus(string id, string sessionId) =>
        _calls.TryGetValue(id, out var call) && call.Session.SessionId == sessionId ? call.Status() : null;

    internal static bool IsCallId(string id) =>
        id.StartsWith("e_", StringComparison.Ordinal) && Guid.TryParseExact(id.AsSpan(2), "N", out _);

    internal Task<ToolResult> PollAsync(AgentSession session, string id, TimeSpan window,
        IProgressSink? progress, CancellationToken cancellationToken) =>
        Owned(session, id, out var call) is { } refusal ? Task.FromResult(refusal) :
            call!.WaitAsync(window, progress, cancellationToken);

    internal async Task<ToolResult> CancelAsync(AgentSession session, string id)
    {
        if (Owned(session, id, out var call) is { } refusal)
            return refusal;
        if (call!.RequestCancel() is not { } cancel)
            return ToolResult.Success("The extension call is already finishing or finished.", ("id", id));
        await cancel.ConfigureAwait(false);
        return ToolResult.Success("Extension call cancellation requested.", ("id", id));
    }

    private ToolResult? Owned(AgentSession session, string id, out ExtensionRoutedCall? call)
    {
        if (!_calls.TryGetValue(id, out call))
            return ToolResult.Failure(ErrorCode.NotFound, "No routed extension call has that id.");
        return call.Session.SessionId == session.SessionId ? null :
            ToolResult.Failure(ErrorCode.NotOwner, "That extension call belongs to another session.");
    }

    internal void SetSessionOpen(string sessionId, string id, bool open)
    {
        if (!ExtensionInvocation.IsId(id))
            return;
        var slot = GetSlot(id);
        lock (slot.Usage)
        {
            if (open)
                slot.OpenSessions.Add(sessionId);
            else
                slot.OpenSessions.Remove(sessionId);
            slot.LastUse = _time.GetUtcNow();
        }
    }

    internal void SessionExpired(string sessionId)
    {
        foreach (var slot in _slots.Values)
            lock (slot.Usage)
                if (slot.OpenSessions.Remove(sessionId))
                    slot.LastUse = _time.GetUtcNow();
    }

    internal async Task<IDisposable> WaitForIdleAsync(string id, CancellationToken cancellationToken)
    {
        var slot = GetSlot(id);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var lease = await AcquireMutationAsync(id, stop.Token).ConfigureAwait(false);
        try
        {
            Task[] active;
            lock (slot.Usage)
                active = slot.Active.Select(call => call.Finished.Task).ToArray();
            await Task.WhenAll(active).WaitAsync(stop.Token).ConfigureAwait(false);
            // A front end can reply before its gate job has finished or even entered the scheduler.
            // Service receipts are registered at admission and remain visible throughout this gap.
            while (HasPendingJobs(slot))
                await Task.Delay(TimeSpan.FromMilliseconds(100), _time, stop.Token).ConfigureAwait(false);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal async Task<IDisposable> AcquireMutationAsync(string id, CancellationToken cancellationToken)
    {
        var slot = GetSlot(id);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await slot.Admission.WaitAsync(stop.Token).ConfigureAwait(false);
        return new Lease(slot.Admission);
    }

    // All management mutations hold the admission lease at the registry swap and through process exit.
    internal Task StopObsoleteAsync(string id, CancellationToken cancellationToken)
    {
        if (!_slots.TryGetValue(id, out var slot) || Volatile.Read(ref slot.Frontend) is not { } frontend ||
            IsCurrent(id, frontend.Package))
            return Task.CompletedTask;
        StopFrontend(frontend);
        return frontend.Stopped.Task.WaitAsync(cancellationToken);
    }

    private async Task RunAsync(Slot slot, string id, string name, JsonElement arguments, ExtensionRoutedCall call, InstalledExtension? openedPackage)
    {
        string? grant = null;
        var registered = false;
        ToolResult? result = null;
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, call.Cancellation);
        try
        {
            await slot.Admission.WaitAsync(admission.Token).ConfigureAwait(false);
            Frontend frontend;
            ExtensionToolDefinition tool;
            Dictionary<string, object?> translated;
            try
            {
                lock (slot.Usage)
                {
                    slot.Active.Add(call);
                    registered = true;
                }
                var package = Resolve(id);
                if (openedPackage is not null && !SamePackage(openedPackage, package))
                    throw ChangedSinceOpen(id);
                frontend = await GetFrontendAsync(slot, package).ConfigureAwait(false);
                if (openedPackage is not null && !SamePackage(openedPackage, frontend.Package))
                    throw ChangedSinceOpen(id);
                tool = frontend.Tools.SingleOrDefault(tool => tool.Name == name) ??
                    throw new ExtensionUnavailableException(ErrorCode.NotFound, $"Extension '{id}' has no tool '{name}'.");
                translated = ExtensionToolPayload.Arguments(tool, arguments, call.Session.Caller);
            }
            finally
            {
                slot.Admission.Release();
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(tool.TimeoutMinutes), _time);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(admission.Token, frontend.Lifetime.Token, deadline.Token);
            var expires = _time.GetUtcNow().AddMinutes(tool.TimeoutMinutes);
            try
            {
                if (tool.NeedsSolidWorks)
                {
                    using var connectionLimit = new CancellationTokenSource(TimeSpan.FromSeconds(frontend.Package.Manifest.Frontend.StartupSeconds), _time);
                    using var connect = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, connectionLimit.Token);
                    var connection = await frontend.Launch.WaitAsync(connect.Token).ConfigureAwait(false);
                    if (connection is null)
                        throw new ExtensionUnavailableException(ErrorCode.ExtensionUnavailable, $"Extension '{id}' lost its authenticated service connection.");
                    lock (_grants.AdmissionGate)
                    {
                        limit.Token.ThrowIfCancellationRequested();
                        if (!frontend.Launch.IsConnected(connection.Value))
                            throw new ExtensionUnavailableException(ErrorCode.ExtensionUnavailable, $"Extension '{id}' lost its authenticated service connection.");
                        grant = _grants.Inject(call.Session, frontend.Launch.Service, tool.Effect, expires, connection.Value, call.AddJob);
                    }
                }

                var metadata = new JsonObject
                {
                    ["sessionLabel"] = AgentSession.SessionRef(call.Session.SessionId),
                    ["client"] = call.Session.DisplayClient,
                    ["caller"] = new JsonObject
                    {
                        ["kind"] = call.Session.Caller.Kind == CallerPlatform.Wsl ? "wsl" : "windows",
                        ["distro"] = call.Session.Caller.Distro,
                    },
                    ["extension"] = new JsonObject { ["id"] = id, ["version"] = frontend.Package.Version },
                    ["deadline"] = expires,
                };
                if (grant is not null)
                    metadata["grant"] = grant;
                call.Running();
                ActiveCallsChanged?.Invoke();
                var progress = new ProgressForwarder(call, frontend.Launch.Token, grant);
                var reply = await frontend.Process.CallToolAsync(name, translated, progress,
                    new RequestOptions { Meta = new JsonObject { ["sw-agent/call"] = metadata } }, limit.Token).ConfigureAwait(false);
                try
                {
                    result = ExtensionToolPayload.Result(reply, call.Session.Caller, _drives, frontend.Launch.Token, grant);
                }
                catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
                {
                    result = ToolResult.Failure(ErrorCode.ExtensionInvalid, "The front end returned an invalid tool result.");
                }
                result = _cut.Apply(result, call.Id, call.Session.Caller);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !admission.IsCancellationRequested &&
                !frontend.Lifetime.IsCancellationRequested)
            {
                result = ToolResult.Failure(ErrorCode.ExtensionTimeout, $"Extension tool '{name}' reached its deadline.");
            }
            catch (McpProtocolException) when (!limit.IsCancellationRequested && !frontend.Process.TransportStopped)
            {
                result = ToolResult.Failure(ErrorCode.ExtensionFailed, "The front end returned an MCP error for this tool call.");
            }
            catch (JsonException) when (!limit.IsCancellationRequested && !frontend.Process.TransportStopped)
            {
                result = ToolResult.Failure(ErrorCode.ExtensionInvalid, "The front end returned an invalid tool response.");
            }
            catch (Exception error) when (!admission.IsCancellationRequested && IsFrontendFailure(error))
            {
                result = ToolResult.Failure(ErrorCode.ExtensionUnavailable, $"Extension '{id}' could not complete the call.");
            }
        }
        catch (OperationCanceledException) when (call.Cancellation.IsCancellationRequested)
        {
            result = ToolResult.Failure(ErrorCode.Cancelled, "The extension call was cancelled.");
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            result = ToolResult.Failure(ErrorCode.BridgeUnavailable, "The bridge is stopping.");
        }
        catch (ExtensionUnavailableException error)
        {
            result = ToolResult.Failure(error.Code, error.Message);
        }
        catch (ArgumentException error)
        {
            result = ToolResult.Failure(ErrorCode.InvalidArgument, error.Message);
        }
#pragma warning disable CA1031 // Even an unexpected failure must terminate the background route and release management leases.
        catch (Exception error)
#pragma warning restore CA1031
        {
            _log.Event("extension.routeFailed", $"{id}: {error.GetType().Name}");
        }
        finally
        {
            try
            {
                if (grant is not null)
                    _grants.Revoke(grant);
            }
            finally
            {
                CompleteCall(slot, id, call, registered, result ??
                    ToolResult.Failure(ErrorCode.ExtensionUnavailable, $"Could not route the call to extension '{id}'."));
            }
        }
    }

    private void CompleteCall(Slot slot, string extension, ExtensionRoutedCall call, bool registered, ToolResult result)
    {
        var jobs = call.Jobs();
        try
        {
            if (call.BeginCompletion())
            {
                result = ToolResult.Failure(ErrorCode.Cancelled, "The extension call was cancelled.");
                foreach (var job in jobs)
                    CancelJob(job, extension);
            }
        }
        finally
        {
            if (registered)
            {
                lock (slot.Usage)
                {
                    slot.Active.Remove(call);
                    slot.Jobs.AddRange(jobs);
                    slot.LastUse = _time.GetUtcNow();
                }
            }
            call.Complete(result);
            ActiveCallsChanged?.Invoke();
        }
    }

    private void CancelJob(RoutedServiceJob job, string id)
    {
        try { _ = job.Cancel(); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            _log.Event("extension.cancelJobUnavailable", $"{id}: {error.GetType().Name}");
        }
    }

    private async Task<Frontend> GetFrontendAsync(Slot slot, InstalledExtension package)
    {
        if (_elevated)
            throw new ExtensionUnavailableException(ErrorCode.ExtensionUnavailable, "Restart SW-Agent without administrator elevation to run extensions.");
        if (slot.Frontend is { } previous)
        {
            if (SamePackage(previous.Package, package) && !previous.Process.TransportStopped &&
                !previous.Lifetime.IsCancellationRequested)
                return previous;
            if (!SamePackage(previous.Package, package))
                StopFrontend(previous);
            await previous.Stopped.Task.ConfigureAwait(false);
            Interlocked.CompareExchange(ref slot.Frontend, null, previous);
        }
        _stop.Token.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        if (slot.ToolsMismatch is { } mismatch && now < mismatch.RetryAt && SamePackage(mismatch.Package, package))
            throw new ExtensionUnavailableException(ErrorCode.ExtensionInvalid, mismatch.Message);
        slot.ToolsMismatch = null;
        TimeSpan remaining = TimeSpan.Zero;
        lock (slot.Failures)
        {
            slot.Failures.RemoveAll(at => now - at > FailureWindow);
            if (slot.Failures.Count != 0)
            {
                var backoff = TimeSpan.FromSeconds(slot.Failures.Count switch { 1 => 1, 2 => 5, _ => 30 });
                remaining = slot.Failures[^1] + backoff - now;
            }
        }
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining, _time, _stop.Token).ConfigureAwait(false);
        // A crash can quarantine while we wait for its old process and backoff to finish.
        package = Resolve(package.Id);
        if (package.Manifest.Frontend is not { } frontendManifest ||
            !ExtensionPackageVerifier.ValidFrontendStartup(frontendManifest.StartupSeconds))
            throw new ExtensionUnavailableException(ErrorCode.ExtensionInvalid, $"Extension '{package.Id}' must set startupSeconds from 1 to 60.");
        var timeout = TimeSpan.FromSeconds(frontendManifest.StartupSeconds);
        using var startup = new CancellationTokenSource(timeout, _time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, startup.Token);
        ExtensionServiceLaunch? launch = null;
        ExtensionFrontendProcess? process = null;
        try
        {
            ExtensionPackageVerifier.ValidateInstalled(Folder(package), package);
            var tools = ReadTools(package);
            launch = _authority.Begin(package.Id, package.Manifest.Frontend.Service);
            process = new(package.Manifest.Frontend.Command, Folder(package), _pipe, launch.Token,
                Path.Combine(_root, "extension-data", package.Id), Path.Combine(_root, "logs", "extensions"), package.Id, _time, _log);
            try
            {
                await process.InitializeAsync(tools, timeout, _log, package.Id, limit.Token).ConfigureAwait(false);
            }
            catch (ExtensionUnavailableException error) when (error.Code == ErrorCode.ExtensionInvalid)
            {
                slot.ToolsMismatch = (package, error.Message, _time.GetUtcNow().AddSeconds(30));
                throw;
            }
            var frontend = new Frontend(package, tools, process, launch);
            Volatile.Write(ref slot.Frontend, frontend);
            _ = ObserveProcessAsync(slot, frontend);
            return frontend;
        }
        catch (ExtensionUnavailableException)
        {
            await CleanupAsync(launch, process).ConfigureAwait(false);
            throw;
        }
        catch (InvalidDataException)
        {
            await CleanupAsync(launch, process).ConfigureAwait(false);
            throw new ExtensionUnavailableException(ErrorCode.ExtensionInvalid, $"Extension '{package.Id}' changed after installation.");
        }
        catch (Exception error) when (IsFrontendFailure(error))
        {
            await CleanupAsync(launch, process).ConfigureAwait(false);
            _stop.Token.ThrowIfCancellationRequested();
            RecordFailure(slot, package.Id, error.GetType().Name);
            throw new ExtensionUnavailableException(ErrorCode.ExtensionUnavailable, $"Extension '{package.Id}' could not start.");
        }
    }

    private async Task ObserveProcessAsync(Slot slot, Frontend frontend)
    {
        var health = frontend.Process.CheckHealthAsync(frontend.Lifetime.Token);
        try
        {
            var completed = await Task.WhenAny(frontend.Process.Exited, frontend.Process.Client.Completion, health).ConfigureAwait(false);
            if (!frontend.Intentional && !_stop.IsCancellationRequested)
                RecordFailure(slot, frontend.Package.Id, completed == health ? "health check failed" : "process or transport stopped");
        }
        finally
        {
            await frontend.Lifetime.CancelAsync().ConfigureAwait(false);
            await CleanupAsync(frontend.Launch, frontend.Process).ConfigureAwait(false);
            try { await health.ConfigureAwait(false); }
            catch (Exception error) when (IsFrontendFailure(error)) { }
            frontend.Stopped.TrySetResult();
        }
    }

    private async Task CleanupAsync(ExtensionServiceLaunch? launch, ExtensionFrontendProcess? process)
    {
        if (launch is not null)
            _authority.End(launch);
        if (process is not null)
        {
            try { await process.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (IsFrontendFailure(error))
            {
                _log.Event("extension.stopFailed", error.GetType().Name);
            }
        }
    }

    private void RecordFailure(Slot slot, string id, string reason)
    {
        _log.Event("extension.frontendLost", $"{id}: {reason}");
        var now = _time.GetUtcNow();
        lock (slot.Failures)
        {
            slot.Failures.RemoveAll(at => now - at > FailureWindow);
            slot.Failures.Add(now);
        }
        try
        {
            if (ExtensionFaults.RecordFrontend(_root, id, now) is { } notice)
                Notice?.Invoke(notice);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            _log.Event("extension.frontendFaultStateUnavailable", error.GetType().Name);
        }
    }

    private InstalledExtension Resolve(string id)
    {
        try
        {
            var package = ExtensionJobs.ReadRegistry(_root).Extensions.SingleOrDefault(item => item.Id == id) ??
                throw new ExtensionUnavailableException(ErrorCode.NotFound, $"Extension '{id}' is not installed.");
            var reason = ExtensionFaults.Disabled(_root, id) ?? package.DisabledReason ??
                (!package.Enabled ? $"Extension '{id}' is disabled." : ExtensionJobs.Compatibility(package.Manifest, _currentApi));
            if (reason is not null)
                throw new ExtensionUnavailableException(ErrorCode.ExtensionDisabled, reason);
            return package;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            throw new ExtensionUnavailableException(ErrorCode.ExtensionInvalid, $"Extension '{id}' could not be resolved.");
        }
    }

    private ExtensionToolDefinition[] ReadTools(InstalledExtension package)
    {
        try { return ExtensionPackageVerifier.ReadTools(Folder(package), package.Manifest); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw new ExtensionUnavailableException(ErrorCode.ExtensionInvalid, $"The tools for '{package.Id}' could not be read.");
        }
    }

    private bool IsCurrent(string id, InstalledExtension running)
    {
        try { return SamePackage(Resolve(id), running); }
        catch (ExtensionUnavailableException) { return false; }
    }

    private string Folder(InstalledExtension package) => Path.Combine(_root, "extensions", package.Id, package.Version);

    private static bool SamePackage(InstalledExtension left, InstalledExtension right) =>
        left.Id == right.Id && left.Version == right.Version && left.Digest == right.Digest &&
        left.InventoryDigest == right.InventoryDigest && left.InstalledAt == right.InstalledAt;

    private static ExtensionUnavailableException ChangedSinceOpen(string id) =>
        new(ErrorCode.ExtensionDisabled, $"Extension '{id}' changed. Call extension_open again.");

    private Slot GetSlot(string id) => _slots.GetOrAdd(id, _ => new Slot(_time.GetUtcNow()));

    private void RegistryChanged(object sender, FileSystemEventArgs args) => _ = StopObsoleteAsync();

    private async Task StopObsoleteAsync()
    {
        try
        {
            foreach (var (id, slot) in _slots)
            {
                await slot.Admission.WaitAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    if (slot.Frontend is { } frontend && !IsCurrent(id, frontend.Package))
                        StopFrontend(frontend);
                }
                finally { slot.Admission.Release(); }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task SweepAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), _time);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                var now = _time.GetUtcNow();
                foreach (var call in _calls.Values)
                    if (call.Finished.Task.IsCompletedSuccessfully && now - call.CompletedAt >= Retention &&
                        _calls.TryRemove(call.Id, out var expired))
                        expired.Dispose();
                foreach (var (id, slot) in _slots)
                {
                    if (!await slot.Admission.WaitAsync(0, _stop.Token).ConfigureAwait(false))
                        continue;
                    try
                    {
                        if (slot.Frontend is { } frontend && (!IsCurrent(id, frontend.Package) || IsIdle(slot, now)))
                            StopFrontend(frontend);
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                    {
                        _log.Event("extension.checkIdleFailed", $"{id}: {error.GetType().Name}");
                    }
                    finally { slot.Admission.Release(); }
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private static bool IsIdle(Slot slot, DateTimeOffset now)
    {
        var jobsPending = HasPendingJobs(slot);
        lock (slot.Usage)
        {
            if (jobsPending)
                slot.LastUse = now;
            return slot.OpenSessions.Count == 0 && slot.Active.Count == 0 && slot.Jobs.Count == 0 &&
                now - slot.LastUse >= IdleLimit;
        }
    }

    private static bool HasPendingJobs(Slot slot)
    {
        RoutedServiceJob[] jobs;
        lock (slot.Usage)
            jobs = [.. slot.Jobs];
        var completed = jobs.Where(job => job.Poll() is null or { Stage: JobStage.Done }).ToHashSet();
        lock (slot.Usage)
        {
            slot.Jobs.RemoveAll(completed.Contains);
            return slot.Jobs.Count > 0;
        }
    }

    private static bool IsFrontendFailure(Exception error) => error is IOException or InvalidDataException or JsonException or
        UnauthorizedAccessException or InvalidOperationException or ArgumentException or Win32Exception or TimeoutException or
        OperationCanceledException or PathFormatException or McpException;

    private static void StopFrontend(Frontend frontend)
    {
        frontend.Intentional = true;
        frontend.Process.Stop();
    }

    public async ValueTask DisposeAsync()
    {
        _registry.Dispose();
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var slot in _slots.Values)
        {
            await slot.Admission.WaitAsync().ConfigureAwait(false);
            try
            {
                if (slot.Frontend is { } frontend)
                {
                    StopFrontend(frontend);
                    await frontend.Stopped.Task.ConfigureAwait(false);
                }
            }
            finally { slot.Admission.Release(); }
        }
        await Task.WhenAll(_calls.Values.Select(call => call.Finished.Task)).ConfigureAwait(false);
        await _sweep.ConfigureAwait(false);
        foreach (var call in _calls.Values)
            call.Dispose();
        _calls.Clear();
    }

    private sealed class Lease(SemaphoreSlim admission) : IDisposable
    {
        public void Dispose() => admission.Release();
    }

    private sealed class Slot(DateTimeOffset now)
    {
        internal SemaphoreSlim Admission { get; } = new(1);
        internal Lock Usage { get; } = new();
        internal HashSet<string> OpenSessions { get; } = new(StringComparer.Ordinal);
        internal HashSet<ExtensionRoutedCall> Active { get; } = [];
        internal List<RoutedServiceJob> Jobs { get; } = [];
        internal List<DateTimeOffset> Failures { get; } = [];
        internal DateTimeOffset LastUse = now;
        internal Frontend? Frontend;
        internal (InstalledExtension Package, string Message, DateTimeOffset RetryAt)? ToolsMismatch;
    }

    private sealed class Frontend(InstalledExtension package, ExtensionToolDefinition[] tools, ExtensionFrontendProcess process,
        ExtensionServiceLaunch launch)
    {
        internal InstalledExtension Package { get; } = package;
        internal ExtensionToolDefinition[] Tools { get; } = tools;
        internal ExtensionFrontendProcess Process { get; } = process;
        internal ExtensionServiceLaunch Launch { get; } = launch;
        internal CancellationTokenSource Lifetime { get; } = new();
        internal TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal volatile bool Intentional;
    }

    private sealed class ProgressForwarder(ExtensionRoutedCall call, string token, string? grant) : IProgress<ProgressNotificationValue>
    {
        public void Report(ProgressNotificationValue value)
        {
            if (value.Progress is >= 0 and <= int.MaxValue && value.Message is { Length: <= 1024 } message &&
                !ExtensionToolPayload.ContainsSecret(message, token, grant))
                call.ReportProgress((int)value.Progress, message);
        }
    }
}
