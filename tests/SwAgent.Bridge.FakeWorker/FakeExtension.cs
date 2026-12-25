using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

namespace SwAgent.FakeWorker;

/// <summary>A stdio MCP peer for tests of the bridge's production process and routing boundary.</summary>
internal static class FakeExtension
{
    private static readonly string[] FirstSaveSummary = ["Give the open test part its first native file path."];

    private static readonly string[] RevisionSummary = ["Read the SolidWorks revision."];

    // The test reads this marker while another front end may append to it: append with read, write and delete sharing, retried
    // while a reader without them (or a scanner) holds the file.
    private static void AppendMarker(string path, string line)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var writer = new StreamWriter(stream);
                writer.WriteLine(line);
                return;
            }
            catch (IOException) when (attempt < 50)
            {
                Thread.Sleep(20);
            }
        }
    }

    internal static int Run(string mode)
    {
        var data = Environment.GetEnvironmentVariable("SW_AGENT_EXTENSION_DATA")!;
        AppendMarker(Path.Combine(data, "starts"), Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (mode == "startup-gated")
        {
            File.WriteAllText(Path.Combine(data, "waiting-for-startup"), "");
            if (!SpinWait.SpinUntil(() => File.Exists(Path.Combine(data, "allow-startup")), TimeSpan.FromSeconds(15)))
                return 3;
        }
        if (mode == "stderr-handle")
            File.WriteAllText(Path.Combine(data, "stderr-handle"),
                GetStdHandle(-12).ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
        var tools = JsonNode.Parse(File.ReadAllText("tools.json"))!;
        using var service = mode is "service" or "qualification" ? Connect() : null;
        using var calls = new RoutedWork(service);
        while (Console.ReadLine() is { } line)
        {
            var request = JsonNode.Parse(line)!;
            var id = request["id"];
            var input = request["params"];
            switch (request["method"]?.GetValue<string>())
            {
                case "initialize":
                    Reply(id, JsonNode.Parse("""
                        {"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"echo","version":"1"}}
                        """));
                    break;
                case "tools/list":
                    Reply(id, mode == "mismatch" ? new JsonObject { ["tools"] = new JsonArray() } : tools.DeepClone());
                    break;
                case "ping":
                    if (mode == "ignore-ping")
                        File.WriteAllText(Path.Combine(data, "ping"), "Ping received");
                    else
                        Reply(id, new JsonObject());
                    break;
                case "notifications/cancelled":
                    if (input?["requestId"] is { } cancelledId && calls.Cancel(cancelledId) || mode != "qualification")
                        File.WriteAllText(Path.Combine(data, "cancelled"), "MCP cancellation received");
                    break;
                case "tools/call":
                    if (mode == "serial" && input?["name"]?.GetValue<string>() == "echo_wait")
                    {
                        File.WriteAllText(Path.Combine(data, "waiting"), "MCP call received");
                        if (!SpinWait.SpinUntil(() => File.Exists(Path.Combine(data, "release")), TimeSpan.FromSeconds(15)))
                            return 3;
                        ReplyTool(id, new JsonObject());
                        break;
                    }
                    Call(id, input!, data, service, calls, mode == "qualification");
                    break;
            }
        }
        return 0;
    }

#pragma warning disable SYSLIB1054 // The fake worker does not enable unsafe code.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetStdHandle(int standardHandle);
#pragma warning restore SYSLIB1054

    private static void Call(JsonNode? id, JsonNode input, string data, NamedPipeClientStream? service,
        RoutedWork calls, bool qualification)
    {
        var meta = input["_meta"]!["sw-agent/call"]!;
        switch (input["name"]?.GetValue<string>())
        {
            case "echo_add":
            case "echo_add_two_integers_1234567890":
                var numbers = input["arguments"]!;
                var receiptId = Guid.NewGuid().ToString("N");
                // The reviewed schema bounds both inputs to Int32 and allows integral values such as 6.0.
                var sum = !qualification
                    ? numbers["a"]!.GetValue<int>() + numbers["b"]!.GetValue<int>()
                    : (long)numbers["a"]!.GetValue<double>() + (long)numbers["b"]!.GetValue<double>();
                File.AppendAllLines(Path.Combine(data, "sums.jsonl"), [new JsonObject
                {
                    ["tool"] = input["name"]!.DeepClone(),
                    ["a"] = numbers["a"]!.DeepClone(),
                    ["b"] = numbers["b"]!.DeepClone(),
                    ["sum"] = sum,
                    ["receipt"] = receiptId,
                }.ToJsonString()]);
                var answer = new JsonObject { ["receipt"] = receiptId, ["sum"] = sum };
                if (qualification)
                    answer["sessionLabel"] = meta["sessionLabel"]!.DeepClone();
                ReplyTool(id, answer);
                return;
            case "echo_crash":
                Environment.Exit(70);
                return;
            case "echo_invalid":
                Reply(id, new JsonObject { ["structuredContent"] = new JsonObject { ["notAnEnvelope"] = true } });
                return;
            case "echo_text_error":
                Reply(id, new JsonObject
                {
                    ["isError"] = true,
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Tool exception. " + new string('x', 4096) }),
                });
                return;
            case "echo_rpc_error":
                Console.WriteLine(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id?.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32603, ["message"] = "Tool RPC error." },
                }.ToJsonString());
                return;
            case "echo_duplicate":
                Reply(id, new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "text", ["text"] = """{"ok":true,"summary":"First","summary":"Second"}""",
                    }),
                });
                return;
            case "echo_bad_path":
                ReplyTool(id, new JsonObject { ["value"] = new JsonObject { ["swPath"] = "relative/files.sldprt" } });
                return;
            case "echo_wait" when qualification:
                calls.Start(id!, async cancellation =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(40), cancellation).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["summary"] = "Echoed.", ["waitedSeconds"] = 40 };
                });
                return;
            case "echo_slow" when qualification:
                return;
            case "echo_test_query" when qualification:
                calls.StartJob(id!, meta["grant"]!.GetValue<string>(), input["arguments"]!.AsObject().Deserialize<JsonElement>(),
                    ServiceProtocol.RunQuery);
                return;
            case "echo_revision" when qualification:
                calls.StartJob(id!, meta["grant"]!.GetValue<string>(), JsonSerializer.SerializeToElement(new
                {
                    extension = "echo", entry = "revision", job = new { },
                    purpose = "Read the installed SolidWorks revision.", summary = RevisionSummary,
                    effects = "read-only", targets = new[] { input["arguments"]!["model"]!.GetValue<string>() },
                }));
                return;
            case "echo_wait":
                File.WriteAllText(Path.Combine(data, "waiting"), "MCP call received");
                Console.WriteLine(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "notifications/progress",
                    ["params"] = new JsonObject
                    {
                        ["progressToken"] = input["_meta"]!["progressToken"]!.DeepClone(),
                        ["progress"] = 1,
                        ["message"] = "test progress",
                    },
                }.ToJsonString());
                return;
            case "echo_service":
                var grant = meta["grant"]!.GetValue<string>();
                using (var outsider = Connect(authenticated: false))
                {
                    var unauthorized = Submit(outsider, grant).GetAwaiter().GetResult();
                    var response = Submit(service!, grant).GetAwaiter().GetResult();
                    ReplyTool(id, new JsonObject
                    {
                        ["receipt"] = JsonNode.Parse(response.GetRawText()),
                        ["unauthorized"] = JsonNode.Parse(unauthorized.GetRawText()),
                    });
                }
                return;
            case "echo_service_read":
                var receipt = Submit(service!, meta["grant"]!.GetValue<string>(), query: true).GetAwaiter().GetResult();
                ReplyTool(id, new JsonObject { ["receipt"] = JsonNode.Parse(receipt.GetRawText()) });
                return;
            case "echo_first_save":
                calls.StartJob(id!, meta["grant"]!.GetValue<string>(), FirstSaveRequest(input["arguments"]!));
                return;
            case "echo_job_cancel":
            case "echo_job_crash":
                // A test may hold the submission back until it has cancelled the call.
                if (File.Exists(Path.Combine(data, "hold-submit")))
                {
                    File.WriteAllText(Path.Combine(data, "submit-held"), "");
                    SpinWait.SpinUntil(() => File.Exists(Path.Combine(data, "allow-submit")), TimeSpan.FromSeconds(30));
                }
                var job = Submit(service!, meta["grant"]!.GetValue<string>(), query: true).GetAwaiter().GetResult();
                if (!job.TryGetProperty("id", out _))
                {
                    var refused = Path.Combine(data, "submit-refused");
                    File.WriteAllText(refused + ".new", job.GetRawText());
                    File.Move(refused + ".new", refused);
                    return;
                }
                // Appear whole: the test reads the file as soon as it exists.
                var jobIdFile = Path.Combine(data, "job-id");
                File.WriteAllText(jobIdFile + ".new", job.GetProperty("id").GetString());
                File.Move(jobIdFile + ".new", jobIdFile);
                if (input["name"]!.GetValue<string>() == "echo_job_crash")
                    Environment.Exit(70);
                return;
            default:
                var args = input["arguments"]!.AsObject();
                var path = args["path"]!.GetValue<string>();
                ReplyTool(id, new JsonObject
                {
                    ["received"] = path, ["rendered"] = new JsonObject { ["swPath"] = path },
                    ["ordinary"] = args["ordinary"]?.DeepClone(), ["sessionLabel"] = meta["sessionLabel"]!.DeepClone(),
                    ["pid"] = Environment.ProcessId,
                });
                return;
        }
    }

    private static NamedPipeClientStream Connect(bool authenticated = true)
    {
        var pipe = new NamedPipeClientStream(".", Environment.GetEnvironmentVariable("SW_AGENT_PIPE")!,
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        pipe.Connect(5000);
        var registration = new ServiceClientRegistration("echo", new string('a', 64), [ServiceProtocol.DelegatedVersion],
            [ServiceProtocol.RunExtensionJob, ServiceProtocol.RunQuery],
            authenticated ? Environment.GetEnvironmentVariable("SW_AGENT_SERVICE_TOKEN") : null);
        HelloLine.WriteAsync(pipe, new AgentHello(ClientRole.App, HelloLine.ProtocolVersion, "0.1.0", Guid.NewGuid().ToString(), CallerPlatform.Windows,
            Service: registration)).GetAwaiter().GetResult();
        var reply = HelloLine.ReadReplyAsync(pipe).GetAwaiter().GetResult();
        if (reply.Service?.Version != ServiceProtocol.DelegatedVersion)
            throw new IOException("Bridge did not accept our service protocol.");
        return pipe;
    }

    private static async Task<JsonElement> Submit(NamedPipeClientStream pipe, string grant, bool query = false)
    {
        await using var framed = new FramedChannel(pipe, leaveOpen: true, ServiceProtocol.MaxFrameBytes);
        var operation = query ? ServiceProtocol.RunQuery : ServiceProtocol.RunExtensionJob;
        var args = query ? """{"code":"holdoff"}""" : """
            {"extension":"echo","entry":"revision","job":{},"purpose":"Read revision.","summary":["Read revision."],"effects":"read-only","targets":["C:\\Fixture\\Echo.SLDPRT"]}
            """;
        await framed.SendAsync(new ServiceSubmitMessage("x5-" + Guid.NewGuid().ToString("N"),
            operation, JsonElement.Parse(args), Grant: grant)).ConfigureAwait(false);
        return ((ServiceReplyMessage)(await framed.ReceiveAsync().ConfigureAwait(false))!).Result;
    }

    private static JsonElement FirstSaveRequest(JsonNode args) =>
        JsonSerializer.SerializeToElement(new
        {
            extension = "echo", entry = "firstSave", job = new { @case = "routed-save" },
            purpose = "Save the disposable routed fixture.",
            summary = FirstSaveSummary,
            effects = "writes-new-files", targets = new[] { "doc:" + args["title"]!.GetValue<string>() },
            outputFolder = args["output"]!.GetValue<string>(), @params = new { fileName = "routed-first-save.sldprt" },
            writeContract = "agent-v1", recoveryPolicy = "agent-managed",
        });

    private sealed class RoutedWork(NamedPipeClientStream? pipe) : IDisposable
    {
        private readonly Lock _sync = new();
        private readonly Dictionary<string, CancellationTokenSource> _calls = new(StringComparer.Ordinal);
        private readonly List<Task> _running = [];
        private readonly SemaphoreSlim _exchange = new(1);
        private readonly CancellationTokenSource _shutdown = new();

        internal bool Cancel(JsonNode id)
        {
            lock (_sync)
            {
                if (!_calls.TryGetValue(id.ToJsonString(), out var call))
                    return false;
                call.Cancel();
                return true;
            }
        }

        internal void StartJob(JsonNode id, string grant, JsonElement request, string operation = ServiceProtocol.RunExtensionJob) =>
            Start(id, async cancellation =>
            {
                var receipt = await ExchangeAsync(new ServiceSubmitMessage("x5-" + Guid.NewGuid().ToString("N"),
                    operation, request, Grant: grant), cancellation).ConfigureAwait(false);
                while (receipt.GetProperty("ok").GetBoolean() && receipt.GetProperty("state").GetString() != "done")
                {
                    await Task.Delay(100, cancellation).ConfigureAwait(false);
                    var jobId = receipt.GetProperty("id").Deserialize<JobId>();
                    receipt = await ExchangeAsync(new ServicePollMessage(jobId), cancellation).ConfigureAwait(false);
                }
                return JsonNode.Parse(receipt.GetProperty("ok").GetBoolean()
                    ? receipt.GetProperty("outcome").GetRawText() : receipt.GetRawText())!;
            });

        private async Task<JsonElement> ExchangeAsync(IpcMessage request, CancellationToken cancellation)
        {
            await _exchange.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                await using var channel = new FramedChannel(pipe!, leaveOpen: true, ServiceProtocol.MaxFrameBytes);
                // An MCP cancel must not leave an unmatched reply on the shared pipe. Only process shutdown interrupts I/O.
                await channel.SendAsync(request, _shutdown.Token).ConfigureAwait(false);
                return await channel.ReceiveAsync(_shutdown.Token).ConfigureAwait(false) is ServiceReplyMessage reply
                    ? reply.Result : throw new EndOfStreamException("The service pipe did not return a reply.");
            }
            finally { _exchange.Release(); }
        }

        internal void Start(JsonNode id, Func<CancellationToken, Task<JsonNode>> work)
        {
            var key = id.ToJsonString();
            var call = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            lock (_sync)
                _calls.Add(key, call);
            _running.RemoveAll(task => task.IsCompletedSuccessfully);
            _running.Add(Task.Run(async () =>
            {
                using (call)
                {
                    try
                    {
                        var outcome = await work(call.Token).ConfigureAwait(false);
                        lock (_sync)
                        {
                            if (!call.IsCancellationRequested)
                                Reply(id, new JsonObject { ["content"] = new JsonArray(), ["structuredContent"] = outcome });
                        }
                    }
                    catch (OperationCanceledException) when (call.IsCancellationRequested) { }
                    catch (IOException error)
                    {
                        lock (_sync)
                        {
                            if (!call.IsCancellationRequested)
                                Reply(id, new JsonObject
                                {
                                    ["content"] = new JsonArray(), ["structuredContent"] = new JsonObject
                                    {
                                        ["ok"] = false, ["summary"] = "The fixture service pipe failed.",
                                        ["error"] = new JsonObject { ["code"] = "extension_unavailable", ["message"] = error.Message },
                                    },
                                });
                        }
                    }
                    finally
                    {
                        lock (_sync)
                            _calls.Remove(key);
                    }
                }
            }));
        }

        public void Dispose()
        {
            _shutdown.Cancel();
            Task.WhenAll(_running).GetAwaiter().GetResult();
            _shutdown.Dispose();
            _exchange.Dispose();
        }
    }

    private static void ReplyTool(JsonNode? id, JsonObject fields)
    {
        fields["ok"] = true;
        fields["summary"] = "Echoed.";
        Reply(id, new JsonObject { ["structuredContent"] = fields, ["content"] = new JsonArray() });
    }

    private static void Reply(JsonNode? id, JsonNode? result) =>
        Console.WriteLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result }.ToJsonString());
}
