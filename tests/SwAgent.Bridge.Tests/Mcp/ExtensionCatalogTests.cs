using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Core;
using SwAgent.Core.Extensions;
using SwAgent.Core.Paths;
#if DEBUG
using System.Text.Json.Nodes;
using ModelContextProtocol;
using SwAgent.EndToEnd.Tests.Support;
#endif
using Xunit;

namespace SwAgent.Bridge.Tests.Mcp;

public sealed class ExtensionCatalogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string SessionId = "the-session-id-is-a-credential";

    [Fact]
    public async Task Session_open_survives_restart_and_expires_after_twenty_four_hours_disconnected()
    {
        using var temp = new TempFolder();
        ExtensionRoutingTests.Install(temp.Path, skillText: new string('x', 25_000));
        var time = new FakeTimeProvider();
        await using var router = ExtensionRoutingTests.CreateRouter(temp.Path, time);
        var session = new AgentSession(SessionId, CallerInfo.Windows, "test");
        var shared = ToolCatalog.Shared().List;
        using (var catalog = new ExtensionCatalog(temp.Path, router, new MemoryLog(), time, null))
        {
            var notices = 0;
            using var connection = catalog.Connect(SessionId, () => notices++);
            var answer = await catalog.CallAsync(session, new CallToolRequestParams
            {
                Name = ExtensionCatalog.OpenTool,
                Arguments = new Dictionary<string, JsonElement> { ["name"] = JsonSerializer.SerializeToElement("echo") },
            }, null, Ct);
            Assert.NotNull(answer);
            var result = answer.ToJson();
            Assert.True(answer.Ok, answer.ToJsonString());
            Assert.True(result["truncated"]!.GetValue<bool>());
            Assert.EndsWith(Path.Combine("skill", "SKILL.md"), result["fullResultPath"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Contains("call them with", result["summary"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.True(answer.ToJsonString().Length <= SwAgent.Bridge.Tools.ResultText.MaxResultChars);
            Assert.Equal(1, notices);
        }
        var sessionText = File.ReadAllText(Path.Combine(temp.Path, "extensions", "sessions.json"));
        Assert.DoesNotContain(SessionId, sessionText, StringComparison.Ordinal);
        Assert.Contains(AgentSession.SessionDigest(SessionId), sessionText, StringComparison.Ordinal);
        using var restarted = new ExtensionCatalog(temp.Path, router, new MemoryLog(), time, null);
        Assert.Contains(restarted.ListFor(shared, SessionId).Tools, ToolIsExposed);
        time.Advance(TimeSpan.FromHours(24));
        Assert.DoesNotContain(restarted.ListFor(shared, SessionId).Tools, ToolIsExposed);
        Assert.Equal("{}", File.ReadAllText(Path.Combine(temp.Path, "extensions", "sessions.json")));
    }

    [Fact]
    public async Task Twelve_entries_bound_open_description_and_only_catalogue_tools_go_to_the_offline_cache()
    {
        using var temp = new TempFolder();
        ExtensionRoutingTests.Install(temp.Path);
        var registry = ExtensionJobs.ReadRegistry(temp.Path);
        var original = Assert.Single(registry.Extensions);
        var entries = Enumerable.Range(1, 12).Select(index =>
        {
            var id = FormattableString.Invariant($"extension-fixture-{index:D2}-long-name");
            const string version = "1.0.0";
            var prefix = FormattableString.Invariant($"f{index:D2}_");
            var definitionName = prefix + new string('a', 28);
            var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "extensions", id, version)).FullName;
            var definition = new
            {
                name = definitionName, description = new string('b', 2_047),
                inputSchema = new { type = "object" }, annotations = new { readOnlyHint = true },
            };
            File.WriteAllText(Path.Combine(folder, "tools.json"),
                JsonSerializer.Serialize(new { tools = new[] { definition } }));
            return original with
            {
                Id = id, Manifest = original.Manifest with { Id = id, ToolPrefix = prefix, Description = new string('c', 160) },
            };
        }).ToArray();
        WriteRegistry(temp.Path, registry with { Extensions = entries });
        await using var router = ExtensionRoutingTests.CreateRouter(temp.Path);
        using var catalog = new ExtensionCatalog(temp.Path, router, new MemoryLog(), TimeProvider.System, null);
        var shared = ToolCatalog.Shared().List;
        var live = catalog.ListFor(shared, SessionId);
        Assert.Equal(shared.Tools.Count + 4, live.Tools.Count);
        var open = Assert.Single(live.Tools, tool => tool.Name == ExtensionCatalog.OpenTool);
        Assert.True(open.Description!.Length < 2048);
        Assert.EndsWith("more: extension_tools()", open.Description, StringComparison.Ordinal);
        var call = Assert.Single(live.Tools, tool => tool.Name == ExtensionCatalog.CallTool);
        Assert.Equal(true, call.Annotations?.DestructiveHint);
        Assert.Null(call.Annotations?.ReadOnlyHint);
        using var offline = JsonDocument.Parse(ToolsJson.Build("test", DateTimeOffset.UtcNow, catalog.OfflineTools));
        Assert.Equal(live.Tools.Select(tool => tool.Name), offline.RootElement.GetProperty("tools").GetProperty("tools")
            .EnumerateArray().Select(tool => tool.GetProperty("name").GetString()));
        var session = new AgentSession(SessionId, CallerInfo.Windows, "test");
        var described = await catalog.CallAsync(session, new CallToolRequestParams
        {
            Name = ExtensionCatalog.ToolsTool,
            Arguments = new Dictionary<string, JsonElement> { ["name"] = JsonSerializer.SerializeToElement(entries[0].Id) },
        }, null, Ct);
        var detail = Assert.Single(described!.ToJson()["value"]!.AsArray());
        Assert.Equal(32, detail!["name"]!.GetValue<string>().Length);
        Assert.Equal(2047, detail["description"]!.GetValue<string>().Length);
    }

#if DEBUG
    [Fact]
    public async Task The_real_shim_relays_only_its_sessions_open_and_close_notifications_and_retains_offline_catalogue()
    {
        const string changed = NotificationMethods.ToolListChangedNotification;
        var instance = FakeWorkers.NewInstance();
        var data = DataRoot.ForCurrentUser(instance);
        var shared = ToolCatalog.Shared().List.Tools.Select(tool => tool.Name).ToArray();
        TimeSpan wait = TimeSpan.FromSeconds(20);
        try
        {
            ExtensionRoutingTests.Install(data.Root);
            var setup = new BridgeSetup { Instance = instance, ExistingDataRoot = data, InstallPackage = false, IncludeTestSleep = false };
            await using var first = ShimClient.Start(instance);
            {
                await using var bridge = await BridgeUnderTest.StartAsync(setup);
                await using var other = ShimClient.Start(instance);
                await first.InitializeAsync();
                await other.InitializeAsync();
                Assert.DoesNotContain("echo_path", await Names(first));
                Assert.DoesNotContain("echo_path", await Names(other));
                // Confirm both shims are connected before counting bridge-originated notifications.
                Assert.False((await first.CallAsync("sw_status", timeout: wait)).IsError);
                Assert.False((await other.CallAsync("sw_status", timeout: wait)).IsError);
                await first.WaitForAsync(_ => Count(first) > 0, wait, "the first shim's connect notification");
                await other.WaitForAsync(_ => Count(other) > 0, wait, "the other shim's connect notification");
                var before = Count(first);
                var otherBefore = Count(other);

                var unopened = await other.CallAsync("echo_path", new JsonObject { ["path"] = @"C:\work" });
                Assert.True(unopened.IsError);
                Assert.Equal("not_found", unopened.Result["error"]!["code"]!.GetValue<string>());
                var message = unopened.Result["error"]!["message"]!.GetValue<string>();
                Assert.Contains(ExtensionCatalog.OpenTool, message, StringComparison.Ordinal);
                Assert.Contains(ExtensionCatalog.CallTool, message, StringComparison.Ordinal);
                var tools = await other.CallAsync(ExtensionCatalog.ToolsTool, Name());
                Assert.False(tools.IsError);
                Assert.False(File.Exists(Path.Combine(data.Root, "extension-data", "echo", "starts")));
                var fallback = await other.CallAsync(ExtensionCatalog.CallTool, new JsonObject
                {
                    ["name"] = "echo", ["tool"] = "echo_path", ["args"] = new JsonObject { ["path"] = @"C:\work" },
                });
                Assert.False(fallback.IsError, fallback.Result.ToJsonString());

                var opened = await first.CallAsync(ExtensionCatalog.OpenTool, Name());
                Assert.False(opened.IsError, opened.Result.ToJsonString());
                await first.WaitForAsync(_ => Count(first) > before, wait, "the bridge's open notification");
                Assert.Contains("echo_path", await Names(first));
                Assert.DoesNotContain("echo_path", await Names(other));
                Assert.Equal(otherBefore, Count(other));
                Assert.False((await first.CallAsync("echo_path", new JsonObject { ["path"] = @"C:\work" })).IsError);
                before = Count(first);
                Assert.False((await first.CallAsync(ExtensionCatalog.CloseTool, Name())).IsError);
                await first.WaitForAsync(_ => Count(first) > before, wait, "the bridge's close notification");
                Assert.DoesNotContain("echo_path", await Names(first));
                Assert.Equal(otherBefore, Count(other));
                Assert.False((await first.CallAsync(ExtensionCatalog.OpenTool, Name())).IsError);
                await first.WaitForAsync(_ => Count(first) > before + 1, wait, "the bridge's second open notification");
            }

            // Quit-marker suppresses any attempt to launch a scheduled task while exercising the offline cache.
            AtomicFile.Write(data.QuitByUserPath, "{}"u8);
            {
                await using var offline = ShimClient.Start(instance);
                await offline.InitializeAsync();
                var offlineTools = await Names(offline);
                Assert.Equal(shared.Length + 4, offlineTools.Length);
                Assert.Contains(ExtensionCatalog.OpenTool, offlineTools);
                Assert.DoesNotContain("echo_path", offlineTools);
                var unavailable = await offline.CallAsync(ExtensionCatalog.OpenTool, Name(), wait);
                Assert.Equal("bridge_unavailable", unavailable.Result["error"]!["code"]!.GetValue<string>());
            }
            {
                var reconnectBefore = Count(first);
                await using var bridge = await BridgeUnderTest.StartAsync(setup);
                await first.WaitForAsync(_ => Count(first) > reconnectBefore, TimeSpan.FromSeconds(45), "the shim to reconnect");
                Assert.Contains("echo_path", await Names(first));
                Assert.False((await first.CallAsync("echo_path", new JsonObject { ["path"] = @"C:\work" })).IsError);
                await using var other = ShimClient.Start(instance);
                await other.InitializeAsync();
                await other.WaitForAsync(_ => Count(other) > 0, wait, "the new shim's connect notification");
                var before = Count(first);
                var otherBefore = Count(other);
                var registry = ExtensionJobs.ReadRegistry(data.Root);
                WriteRegistry(data.Root, registry with { Extensions = [Assert.Single(registry.Extensions) with { Enabled = false }] });
                await first.WaitForAsync(_ => Count(first) > before, wait, "the bridge's disable notification");
                await other.WaitForAsync(_ => Count(other) > otherBefore, wait, "the bridge's global disable notification");
                Assert.DoesNotContain("echo_path", await Names(first));
                Assert.DoesNotContain(ExtensionCatalog.OpenTool, await Names(other));
                var liveSharedList = await other.RequestAsync("tools/list", new JsonObject(), wait);
                var expected = JsonSerializer.SerializeToElement(ToolCatalog.Shared().List,
                    McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(ListToolsResult)));
                var actual = JsonSerializer.SerializeToElement(liveSharedList["result"]);
                Assert.True(JsonElement.DeepEquals(expected, actual), $"Shared tools changed on the live wire. {actual}");
                var disabled = await first.CallAsync("echo_path");
                Assert.Equal("extension_disabled", disabled.Result["error"]!["code"]!.GetValue<string>());
            }
        }
        finally
        {
            var isolated = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwAgentData-" + instance);
            Assert.Equal(Path.GetFullPath(isolated), Path.GetFullPath(data.Root), ignoreCase: true);
            if (Directory.Exists(isolated))
                Directory.Delete(isolated, recursive: true);
        }

        static JsonObject Name() => new() { ["name"] = "echo" };
        static int Count(ShimClient shim) => shim.Notifications.Count(name => name == changed);
        async Task<string[]> Names(ShimClient shim)
        {
            var list = await shim.RequestAsync("tools/list", new JsonObject(), wait);
            return [.. list["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>())];
        }
    }
#endif

    private static bool ToolIsExposed(Tool tool) => tool.Name == "echo_path";

    private static void WriteRegistry(string root, ExtensionRegistry registry) =>
        AtomicFile.Write(ExtensionJobs.RegistryPath(root), JsonSerializer.SerializeToUtf8Bytes(registry, JsonSerializerOptions.Web));
}
