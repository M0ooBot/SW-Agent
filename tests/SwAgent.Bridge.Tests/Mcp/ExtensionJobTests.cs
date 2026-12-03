using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Mcp;
using SwAgent.Core.Extensions;
using SwAgent.Core.Errors;
using Xunit;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Tests.Mcp;

public sealed class ExtensionJobTests
{
    private static readonly string[] RevisionSummary = ["Read"];
    private static readonly string[] Targets = ["doc:Part1"];

    [Fact]
    public void Entry_declarations_require_known_effects_and_bound_parameters()
    {
        var entry = new ExtensionEntry("part.build", "Fixture.Build", ["edits-open-document"], ["part"], ["swInputDimValOnCreate"]);
        Assert.True(ExtensionCompatibility.ValidEntry(entry));
        Assert.False(ExtensionCompatibility.ValidEntry(entry with { Effects = ["unknown"] }));
        Assert.False(ExtensionCompatibility.ValidEntry(entry with { Effects = ["read-only", "read-only"] }));
        Assert.False(ExtensionCompatibility.ValidEntry(entry with { Name = "../build" }));
        Assert.Throws<ArgumentException>(() => ExtensionJobs.RequireScope(entry, ["edits-open-document"], "modifies-models", new()));
        Assert.Throws<ArgumentException>(() => ExtensionJobs.RequireScope(entry, ["read-only"], "edits-open-document", new()));
        Assert.Throws<ArgumentException>(() => ExtensionJobs.RequireScope(entry, null, "edits-open-document", Scope("assembly", "swInputDimValOnCreate")));
        Assert.Throws<ArgumentException>(() => ExtensionJobs.RequireScope(entry, null, "edits-open-document", Scope("part", "other")));
        ExtensionJobs.RequireScope(entry, ["edits-open-document"], "edits-open-document", Scope("part", "swInputDimValOnCreate"));
        ExtensionJobs.RequireScope(entry, ["edits-open-document"], "edits-open-document", new JsonObject
        {
            ["params"] = new JsonObject { ["expectNoNetChange"] = true, ["transformTolerance"] = 1e-8 },
        });

        static JsonObject Scope(string kind, string preference) => new()
        {
            ["newDocument"] = kind,
            ["params"] = new JsonObject { ["preferences"] = new JsonArray(preference) },
        };
    }

    [Fact]
    public void Release_selection_requires_connection_identity_and_uses_only_the_accepted_worker_inventory()
    {
        var root = Directory.CreateTempSubdirectory("sw-agent-extension-install-").FullName;
        try
        {
            var entry = new ExtensionEntry("revision", "Fixture.Revision", ["read-only"]);
            var manifest = new ExtensionManifest(1, "echo", "Echo", "1.0.0", new("Fixture", "example"),
                "Read the attached revision.", new(1, "*", "*"), [], "echo_",
                new("worker/Echo.dll", [entry]), new(["frontend/echo.exe"], "echo", 10), "tools.json", null);
            var package = Path.Combine(root, "extensions", "echo", "1.0.0");
            var worker = Directory.CreateDirectory(Path.Combine(package, "worker")).FullName;
            var module = Path.Combine(worker, "Echo.dll");
            File.WriteAllText(module, "original");
            var hashes = WorkerLibraryFiles.Capture(worker);
            var installed = new InstalledExtension("echo", "1.0.0", "https://github.com/example/echo/releases/tag/v1.0.0",
                new string('1', 64), manifest, hashes, true, DateTimeOffset.UnixEpoch, ["read-only"]);
            File.WriteAllBytes(ExtensionJobs.RegistryPath(root),
                JsonSerializer.SerializeToUtf8Bytes(new ExtensionRegistry(1, [installed]), JsonSerializerOptions.Web));

            var arguments = JsonSerializer.SerializeToElement(new
            {
                extension = "echo", entry = "revision", job = new { name = "Täst" }, purpose = "Read revision.",
                summary = RevisionSummary, effects = "read-only", targets = Targets,
            });
            Assert.Throws<ArgumentException>(() => ExtensionJobs.Prepare(arguments, root, "echo", null, false));
            Assert.Throws<ArgumentException>(() => ExtensionJobs.Prepare(arguments, root, "other", "echo", false));
            var (scope, invocation) = ExtensionJobs.Prepare(arguments, root, "echo", "echo", false);
            Assert.Equal("example", invocation.Publisher);
            Assert.Equal(hashes["Echo.dll"], invocation.WorkerHashes["Echo.dll"]);
            Assert.False(scope.TryGetProperty("job", out _));

            File.WriteAllText(module, "replacement");
            var dishonest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(module)));
            File.WriteAllText(Path.Combine(package, "package.json"), JsonSerializer.Serialize(new
            {
                files = new[] { new { path = "worker/Echo.dll", sha256 = dishonest } },
            }));
            var tampered = ExtensionJobs.Prepare(arguments, root, "echo", "echo", false).Invocation;
            Assert.Equal(invocation.WorkerHashes["Echo.dll"], tampered.WorkerHashes["Echo.dll"]);
            Assert.Contains("recorded SHA-256", Assert.Throws<IOException>(() => WorkerLibraryFiles.Resolve(tampered)).Message,
                StringComparison.Ordinal);

            var incompatible = manifest with { Requires = new(99, "*", "*") };
            File.WriteAllBytes(ExtensionJobs.RegistryPath(root), JsonSerializer.SerializeToUtf8Bytes(
                new ExtensionRegistry(1, [installed with { Manifest = incompatible }]), JsonSerializerOptions.Web));
            Assert.Equal(ErrorCode.ExtensionDisabled, Assert.Throws<ExtensionUnavailableException>(
                () => ExtensionJobs.Prepare(arguments, root, "echo", "echo", false)).Code);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void SolidWorks_faults_warn_without_disabling_worker_losses_disable_at_three()
    {
        var root = Directory.CreateTempSubdirectory("sw-agent-extension-faults-").FullName;
        try
        {
            var now = DateTimeOffset.UtcNow;
            Assert.NotNull(ExtensionFaults.Record(root, "echo", now, solidWorks: true));
            Assert.Null(ExtensionFaults.Record(root, "echo", now, solidWorks: false));
            Assert.Null(ExtensionFaults.Record(root, "echo", now.AddMinutes(11), solidWorks: false));
            Assert.Null(ExtensionFaults.Record(root, "echo", now.AddMinutes(12), solidWorks: false));
            Assert.Null(ExtensionFaults.Disabled(root, "echo"));
            Assert.Contains("three worker losses", ExtensionFaults.Record(root, "echo", now.AddMinutes(13), solidWorks: false),
                StringComparison.Ordinal);
            Assert.NotNull(ExtensionFaults.Disabled(root, "echo"));
            Assert.Null(ExtensionFaults.Disabled(root, "echo2"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
