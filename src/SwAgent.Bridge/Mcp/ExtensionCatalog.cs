using SwAgent.Core.Ipc;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Tools;
using SwAgent.Core;
using SwAgent.Core.Errors;
using SwAgent.Core.Extensions;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Mcp;

/// <summary>Package discovery and the session-local set of exposed extension tools.</summary>
internal sealed class ExtensionCatalog : IDisposable
{
    internal const string OpenTool = "extension_open";
    internal const string CloseTool = "extension_close";
    internal const string ToolsTool = "extension_tools";
    internal const string CallTool = "extension_call";
    private const string OpenDescription = "Open a SolidWorks extension in this session to list its tools and read its skill. Use an extension id.";
    private const string Fallback = "If these tools are not in your tool list, call them with `extension_call`.";
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private static readonly Tool OpenDefinition = Define(OpenTool, OpenDescription, requireName: true);
    private static readonly Tool[] OtherDefinitions =
    [
        Define(CloseTool, "Close an extension and remove its tools from this session's list.", requireName: true),
        Define(ToolsTool, "List all installed extensions and their availability, or read one extension's tool names, descriptions and input schemas. Does not start it."),
        Define(CallTool, "Call an enabled extension tool by exact name with its arguments, without opening it. This can write to SolidWorks and bypasses agent rules keyed to the routed tool name.",
            requireName: true, routed: true),
    ];

    private readonly Lock _gate = new();
    private readonly string _root;
    private readonly string _sessionsPath;
    private readonly ExtensionRouter _router;
    private readonly IBridgeLog _log;
    private readonly TimeProvider _time;
    private readonly IPathSystem? _drives;
    private readonly int _currentApi;
    private readonly FileSystemWatcher _watch;
    private readonly ITimer _sweep;
    private readonly Dictionary<string, SessionState> _saved;
    private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _retiredTools = new(StringComparer.Ordinal);
    private Dictionary<string, PackageEntry>? _packages;
    private bool _disposed;

    internal ExtensionCatalog(string root, ExtensionRouter router, IBridgeLog log, TimeProvider time, IPathSystem? drives,
        int currentApi = ExtensionJobs.CurrentExtensionApi)
    {
        _root = root;
        _router = router;
        _log = log;
        _time = time;
        _drives = drives;
        _currentApi = currentApi;
        var directory = Path.Combine(root, "extensions");
        Directory.CreateDirectory(directory);
        _sessionsPath = Path.Combine(directory, "sessions.json");
        _saved = ReadSessions();
        _watch = new FileSystemWatcher(directory)
        {
            Filters = { "installed.json", "faults.json" },
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
        };
        _watch.Changed += RegistryChanged;
        _watch.Created += RegistryChanged;
        _watch.Deleted += RegistryChanged;
        _watch.Renamed += RegistryChanged;
        _watch.Error += (_, _) => Refresh();
        _watch.EnableRaisingEvents = true;
        Refresh();
        _sweep = time.CreateTimer(_ => Refresh(heartbeat: true), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    internal event Action? CatalogChanged;

    internal Tool[] OfflineTools { get; private set; } = [];

    internal IDisposable Connect(string sessionId, Action notify)
    {
        var digest = AgentSession.SessionDigest(sessionId);
        lock (_gate)
        {
            Refresh();
            if (!_connections.TryGetValue(digest, out var connection))
            {
                connection = new Connection(sessionId);
                _connections.Add(digest, connection);
                if (_saved.TryGetValue(digest, out var state))
                {
                    foreach (var id in state.Open.Keys)
                        _router.SetSessionOpen(sessionId, id, true);
                    Save(digest, state.Open);
                }
            }
            connection.Notify += notify;
        }
        return new Subscription(() => Disconnect(digest, notify));
    }

    internal ListToolsResult ListFor(ListToolsResult shared, string sessionId)
    {
        var digest = AgentSession.SessionDigest(sessionId);
        lock (_gate)
        {
            Refresh();
            if (OfflineTools.Length == 0)
                return shared;
            var opened = _saved.GetValueOrDefault(digest);
            return new ListToolsResult
            {
                Tools = [.. shared.Tools, .. OfflineTools, .. Packages.Values
                    .Where(entry => opened?.Open.ContainsKey(entry.Package.Id) == true)
                    .SelectMany(entry => entry.Tools)],
            };
        }
    }

    internal void Refresh() => Refresh(heartbeat: false);

    private void RegistryChanged(object sender, FileSystemEventArgs args) => Refresh();

    private void Refresh(bool heartbeat)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            Dictionary<string, PackageEntry> latest;
            try
            {
                latest = ExtensionJobs.ReadRegistry(_root).Extensions.OrderBy(package => package.Id, StringComparer.Ordinal)
                    .ToDictionary(package => package.Id, CreateEntry, StringComparer.Ordinal);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                _log.Event("extension.catalogUnavailable", error.Message);
                return;
            }
            var changed = _packages is null || latest.Count != _packages.Count ||
                latest.Any(pair => !_packages.TryGetValue(pair.Key, out var previous) ||
                    previous.Identity != pair.Value.Identity || previous.Reason != pair.Value.Reason || previous.Enabled != pair.Value.Enabled);
            if (changed)
            {
                if (_packages is not null)
                    RecordRetiredTools(latest);
                _packages = latest;
                var enabled = latest.Values.Where(entry => entry.Enabled).ToArray();
                OfflineTools = enabled.Length == 0 ? [] : [CatalogueDefinition(enabled), .. OtherDefinitions];
            }
            if (PruneSessions(heartbeat))
                WriteSessions();
            if (changed)
            {
                CatalogChanged?.Invoke();
                foreach (var connection in _connections.Values)
                    connection.Signal();
            }
        }
    }

    private void RecordRetiredTools(Dictionary<string, PackageEntry> latest)
    {
        foreach (var previous in Packages.Values)
        {
            var id = previous.Package.Id;
            var next = latest.GetValueOrDefault(id);
            if (next is not null && next.Identity == previous.Identity)
                continue;
            foreach (var old in previous.Tools)
                _retiredTools[old.Name] = next is null ? $"Extension '{id}' was removed." :
                    $"Extension '{id}' changed and no longer offers '{old.Name}'. Use extension_tools to check its current tools.";
        }
    }

    private Dictionary<string, PackageEntry> Packages => _packages ?? [];

    private PackageEntry CreateEntry(InstalledExtension package)
    {
        var reason = ExtensionFaults.Disabled(_root, package.Id) ?? package.DisabledReason ??
            ExtensionJobs.Compatibility(package.Manifest, _currentApi) ?? (!package.Enabled ? "Disabled in the tray." : null);
        var identity = new PackageIdentity(package.Version, package.Digest, package.InventoryDigest, package.InstalledAt);
        if (_packages?.GetValueOrDefault(package.Id) is { } current && current.Identity == identity && current.Reason == reason)
            return current;
        try
        {
            var definitions = ExtensionPackageVerifier.ReadTools(Folder(package), package.Manifest);
            var tools = definitions.Select(definition => (Tool)JsonSerializer.Deserialize(definition.Definition,
                McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(Tool)))!).ToArray();
            return new PackageEntry(package, identity, reason, tools);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            _log.Event("extension.catalogToolsUnavailable", error.Message);
            return new PackageEntry(package, identity, reason, [], "The installed tool definitions could not be read.");
        }
    }

    internal async Task<ToolResult?> CallAsync(AgentSession session, CallToolRequestParams request, IProgressSink? progress,
        CancellationToken cancellationToken, Action<ExtensionRouteStatus>? routeStarted = null)
    {
        ToolArguments? args = null;
        PackageEntry? direct = null;
        lock (_gate)
        {
            Refresh();
            var definition = request.Name == OpenTool ? OpenDefinition : OtherDefinitions.FirstOrDefault(tool => tool.Name == request.Name);
            if (definition is not null)
            {
                try { args = ToolArguments.Bind(definition, request.Arguments); }
                catch (ToolArgumentException error) { return ToolResult.Failure(ErrorCode.InvalidArgument, error.Message); }
            }
            else
            {
                direct = Packages.Values.FirstOrDefault(entry => entry.Tools.Any(tool => tool.Name == request.Name) ||
                    entry.Reason is not null && request.Name.StartsWith(entry.Package.Manifest.ToolPrefix, StringComparison.Ordinal));
                if (direct is null)
                {
                    return _retiredTools.TryGetValue(request.Name, out var retired) ?
                        ToolResult.Failure(ErrorCode.NotFound, retired) : null;
                }
                if (direct.Reason is { } reason)
                    return Unavailable(direct.Package.Id, reason);
                if (_saved.GetValueOrDefault(AgentSession.SessionDigest(session.SessionId))?.Open.ContainsKey(direct.Package.Id) != true)
                    return ToolResult.Failure(ErrorCode.NotFound, $"'{request.Name}' belongs to '{direct.Package.Id}', which is not open in this session. Use extension_open or extension_call.");
            }
        }
        if (direct is not null)
            return await _router.CallAsync(session, direct.Package.Id, request.Name,
                JsonSerializer.SerializeToElement(request.Arguments ?? new Dictionary<string, JsonElement>()),
                cancellationToken, progress, direct.Package, routeStarted).ConfigureAwait(false);
        var id = args!.String("name");
        return request.Name switch
        {
            OpenTool => await OpenAsync(session, id!, cancellationToken).ConfigureAwait(false),
            CloseTool => Close(session.SessionId, id!),
            ToolsTool => Describe(id),
            CallTool => await _router.CallAsync(session, id!, args.String("tool")!, args.ObjectValue("args"),
                cancellationToken, progress, started: routeStarted).ConfigureAwait(false),
            _ => throw new InvalidOperationException("Unknown extension catalogue tool."),
        };
    }

    private async Task<ToolResult> OpenAsync(AgentSession session, string id, CancellationToken cancellationToken)
    {
        PackageEntry entry;
        lock (_gate)
        {
            if (!Packages.TryGetValue(id, out entry!))
                return Missing(id);
            if (entry.Reason is { } reason)
                return Unavailable(id, reason);
            if (entry.ToolError is { } toolError)
                return ToolResult.Failure(ErrorCode.ExtensionInvalid, toolError);
        }
        var package = entry.Package;
        var skillPath = package.Manifest.Skill is { } path ? Path.Combine(Folder(package), path) : null;
        string? skill = null;
        string? callerPath = null;
        try
        {
            if (skillPath is not null)
            {
                skill = await File.ReadAllTextAsync(skillPath, cancellationToken).ConfigureAwait(false);
                callerPath = PathTranslator.ToCaller(skillPath, session.Caller, _drives);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PathFormatException)
        {
            return ToolResult.Failure(ErrorCode.ExtensionInvalid, $"The skill for '{id}' could not be read. {error.Message}");
        }
        if (await _router.OpenAsync(id, cancellationToken).ConfigureAwait(false) is { } failure)
            return failure;
        lock (_gate)
        {
            Refresh();
            if (!Packages.TryGetValue(id, out var current))
                return Missing(id);
            if (current.Reason is { } reason)
                return Unavailable(id, reason);
            if (current.Identity != entry.Identity)
                return ToolResult.Failure(ErrorCode.ExtensionDisabled, $"Extension '{id}' changed while opening it. Call extension_open again.");
            cancellationToken.ThrowIfCancellationRequested();
            var digest = AgentSession.SessionDigest(session.SessionId);
            var set = CopyOpen(digest);
            if (set.TryAdd(id, entry.Identity))
            {
                Save(digest, set);
                if (_connections.TryGetValue(digest, out var connection))
                {
                    _router.SetSessionOpen(session.SessionId, id, true);
                    connection.Signal();
                }
            }
        }
        var summary = $"Opened '{id}'. {Fallback}";
        ToolResult Build(string? text, bool truncated) =>
            ToolResult.Success(summary, ("id", id), ("name", package.Manifest.Name), ("version", package.Version),
                ("publisher", package.Manifest.Publisher.Name),
                ("tools", new JsonArray([.. entry.Tools.Select(tool => (JsonNode?)tool.Name)])), ("skill", text))
                .Edit(body =>
                {
                    if (truncated)
                    {
                        body["truncated"] = true;
                        body["fullResultPath"] = callerPath;
                    }
                });
        return skill is null ? Build(null, false) : ResultText.Fit(skill, Build).Result;
    }

    private ToolResult Close(string sessionId, string id)
    {
        var digest = AgentSession.SessionDigest(sessionId);
        lock (_gate)
        {
            Refresh();
            var set = CopyOpen(digest);
            if (set.Remove(id))
            {
                Save(digest, set);
                _router.SetSessionOpen(sessionId, id, false);
                if (_connections.TryGetValue(digest, out var connection))
                    connection.Signal();
            }
            else if (!Packages.ContainsKey(id))
                return Missing(id);
        }
        return ToolResult.Success($"Closed '{id}' in this session.", ("id", id));
    }

    private ToolResult Describe(string? id)
    {
        lock (_gate)
        {
            if (id is null)
                return ToolResult.Success("Installed extensions.", ("value", new JsonArray([.. Packages.Values.Select(entry =>
                    (JsonNode)new JsonObject
                    {
                        ["id"] = entry.Package.Id, ["description"] = entry.Package.Manifest.Description,
                        ["version"] = entry.Package.Version, ["publisher"] = entry.Package.Manifest.Publisher.Name,
                        ["enabled"] = entry.Enabled, ["reason"] = entry.Reason ?? entry.ToolError,
                    })])));
            if (!Packages.TryGetValue(id, out var package))
                return Missing(id);
            if (package.ToolError is { } error)
                return ToolResult.Failure(ErrorCode.ExtensionInvalid, error);
            var tools = new JsonArray([.. package.Tools.Select(tool => (JsonNode)new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.GetRawText(),
            })]);
            return ToolResult.Success($"Tools in '{id}'.", ("value", tools));
        }
    }

    private bool PruneSessions(bool heartbeat)
    {
        var dirty = false;
        var now = _time.GetUtcNow();
        foreach (var (digest, state) in _saved.ToArray())
        {
            var connection = _connections.GetValueOrDefault(digest);
            var set = new Dictionary<string, PackageIdentity>(state.Open, StringComparer.Ordinal);
            if (connection is null && now - state.LastSeen >= Retention)
            {
                _saved.Remove(digest);
                dirty = true;
                continue;
            }
            if (_packages is not null)
                foreach (var (id, identity) in state.Open)
                    if (!Packages.TryGetValue(id, out var entry) || !entry.Enabled || entry.Identity != identity)
                    {
                        set.Remove(id);
                        if (connection is not null)
                            _router.SetSessionOpen(connection.SessionId, id, false);
                    }
            if (set.Count == 0)
            {
                _saved.Remove(digest);
                dirty = true;
            }
            else if (set.Count != state.Open.Count || heartbeat && connection is not null)
            {
                _saved[digest] = new SessionState(connection is null ? state.LastSeen : now, set);
                dirty = true;
            }
        }
        return dirty;
    }

    private Dictionary<string, PackageIdentity> CopyOpen(string digest) =>
        _saved.TryGetValue(digest, out var state) ? new(state.Open, StringComparer.Ordinal) : new(StringComparer.Ordinal);

    private void Disconnect(string digest, Action notify)
    {
        lock (_gate)
        {
            if (!_connections.TryGetValue(digest, out var connection) || connection.Remove(notify))
                return;
            _connections.Remove(digest);
            _router.SessionExpired(connection.SessionId);
            if (_saved.TryGetValue(digest, out var state))
                Save(digest, state.Open);
        }
    }

    private void Save(string digest, Dictionary<string, PackageIdentity> opened)
    {
        if (opened.Count == 0)
            _saved.Remove(digest);
        else
            _saved[digest] = new SessionState(_time.GetUtcNow(), opened);
        WriteSessions();
    }

    private Dictionary<string, SessionState> ReadSessions()
    {
        try
        {
            if (!File.Exists(_sessionsPath))
                return new(StringComparer.Ordinal);
            var sessions = JsonSerializer.Deserialize<Dictionary<string, SessionState>>(File.ReadAllBytes(_sessionsPath), JsonSerializerOptions.Web);
            return sessions?.Where(item => item.Key.Length == 64 && item.Key.All(Uri.IsHexDigit) &&
                item.Value?.Open is not null).ToDictionary(StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.Event("extension.sessionsUnavailable", error.Message);
            return new(StringComparer.Ordinal);
        }
    }

    private void WriteSessions()
    {
        try { AtomicFile.Write(_sessionsPath, JsonSerializer.SerializeToUtf8Bytes(_saved, JsonSerializerOptions.Web)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.Event("extension.sessionsWriteFailed", error.Message);
        }
    }

    private static Tool CatalogueDefinition(PackageEntry[] enabled)
    {
        var heading = OpenDescription + "\nEnabled extensions:";
        var lines = enabled.Select(entry => $"\n{entry.Package.Id}: {entry.Package.Manifest.Description}").ToArray();
        var text = heading + string.Concat(lines);
        if (text.Length >= 2048)
        {
            var count = 0;
            var length = heading.Length;
            for (; count < lines.Length; count++)
            {
                var suffix = More(lines.Length - count - 1);
                if (length + lines[count].Length + suffix.Length >= 2048)
                    break;
                length += lines[count].Length;
            }
            text = heading + string.Concat(lines.Take(count)) + More(lines.Length - count);
        }

        static string More(int count) => FormattableString.Invariant($"\nand {count} more: extension_tools()");
        return new Tool
        {
            Name = OpenTool, Description = text, InputSchema = OpenDefinition.InputSchema,
            Annotations = OpenDefinition.Annotations,
        };
    }

    private static Tool Define(string name, string description, bool requireName = false, bool routed = false)
    {
        var properties = new JsonObject { ["name"] = new JsonObject { ["type"] = "string", ["maxLength"] = 40 } };
        var required = new JsonArray();
        if (requireName)
            required.Add("name");
        if (routed)
        {
            properties["tool"] = new JsonObject { ["type"] = "string", ["maxLength"] = 32 };
            properties["args"] = new JsonObject { ["type"] = "object" };
            required.Add("tool");
            required.Add("args");
        }
        var tool = new Tool
        {
            Name = name, Description = description,
            InputSchema = JsonSerializer.SerializeToElement(new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required }),
            Annotations = routed ? new ToolAnnotations { DestructiveHint = true } : new ToolAnnotations { ReadOnlyHint = true },
        };
        ToolArguments.CheckSchema(tool);
        return tool;
    }

    private string Folder(InstalledExtension package) => Path.Combine(_root, "extensions", package.Id, package.Version);

    private static ToolResult Missing(string id) => !ExtensionInvocation.IsId(id) ?
        ToolResult.Failure(ErrorCode.InvalidArgument, "Invalid extension id.") :
        ToolResult.Failure(ErrorCode.NotFound, $"Extension '{id}' is not installed.");

    private static ToolResult Unavailable(string id, string reason) =>
        ToolResult.Failure(ErrorCode.ExtensionDisabled, $"Extension '{id}' is unavailable. {reason}");

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        _watch.Dispose();
        _sweep.Dispose();
    }

    private sealed record PackageIdentity(string Version, string Digest, string? InventoryDigest, DateTimeOffset InstalledAt);
    private sealed record SessionState(DateTimeOffset LastSeen, Dictionary<string, PackageIdentity> Open);
    private sealed record PackageEntry(InstalledExtension Package, PackageIdentity Identity, string? Reason, Tool[] Tools, string? ToolError = null)
    {
        internal bool Enabled => Reason is null;
    }

    private sealed class Connection(string sessionId)
    {
        internal string SessionId { get; } = sessionId;
        internal event Action? Notify;
        internal bool Remove(Action notify)
        {
            Notify -= notify;
            return Notify is not null;
        }
        internal void Signal() => Notify?.Invoke();
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        public void Dispose() => unsubscribe();
    }
}
