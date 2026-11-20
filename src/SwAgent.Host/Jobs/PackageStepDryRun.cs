using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Scopes the reviewed STEP import script's simulation against private backups and an empty expected diff.</summary>
internal static class PackageStepDryRun
{
    private const string SourceArchive = "source-tree";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    private sealed record Tree(string Path, WriteFileIdentity Identity, DateTime LastWriteUtc, WriteOutputEntry[] Entries);
    private sealed record Scope(Tree Source, Tree Output, bool Recurse);

    internal static JsonObject Inspect(PackageDryRunPreflightRequest request, AttachedInstance instance, DataRoot data, CancellationToken cancel)
    {
        var scope = InspectScope(request.Instance, request.Package, instance, data, cancel);
        return new JsonObject
        {
            ["summary"] = "Inspected the packaged STEP dry-run scope.",
            ["packageDryRunScope"] = JsonSerializer.SerializeToNode(scope, Wire),
        };
    }

    internal static JsonObject Run(PackageDryRunActRequest request, AttachedInstance instance, DataRoot data,
        Action<ChangeBoundary> acknowledge, Func<Action<string>, JsonNode?> execute, Action<JobFinding> report, CancellationToken cancel)
    {
        var plan = request.Plan;
        var scope = InspectScope(plan.Instance, plan.Package, instance, data, cancel);
        var actual = JsonSerializer.SerializeToElement(scope, Wire);
        if (!JsonElement.DeepEquals(actual, plan.Scope))
            throw new IOException("The source or output tree changed after packaged STEP preflight.");

        var app = (ISldWorks)instance.App;
        using var source = OutputDirectory.Pin(scope.Source.Path, ClosedStepAct.Identity(scope.Source.Identity));
        using var output = OutputDirectory.Pin(scope.Output.Path, ClosedStepAct.Identity(scope.Output.Identity));
        using var work = ClosedStepAct.NewBackupDirectory(data, request.ChangeId);
        var directories = Directories(scope.Source, scope.Recurse).Concat(Directories(scope.Output, recursive: true));
        var files = FilePaths(scope.Source).Concat(FilePaths(scope.Output));
        using var observation = FileWriteObservation.ArmTree(files, directories, cancel);
        observation.CaptureBaseline(cancel);
        var protectedFiles = Files(scope.Source);
        using var inputBackup = StepOutputBackup.Capture(source, work, null, new HashSet<FileObjectIdentity>(),
            scope.Source.Entries, cancel, SourceArchive, scope.Recurse, IsNeutralInput, observeFiles: false);
        using var outputBackup = StepOutputBackup.Capture(output, work, null, protectedFiles, scope.Output.Entries, cancel, observeFiles: false);
        var manifest = Path.Combine(work.Path, "manifest.json");
        var archive = new JsonObject
        {
            ["changeId"] = request.ChangeId,
            ["planHash"] = request.PlanHash,
            ["scope"] = JsonSerializer.SerializeToNode(scope, Wire),
            ["sourceBackups"] = JsonSerializer.SerializeToNode(inputBackup.Entries, Wire),
            ["outputBackups"] = JsonSerializer.SerializeToNode(outputBackup.Entries, Wire),
            ["stage"] = "backed_up",
        };
        Save();
        using var ui = new UiDocumentScope();
        var baseline = ClosedStepAct.CaptureSession(app, ui, cancel);
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new WritePreflight.BusyException($"SolidWorks cannot be inspected right now: {busy}");
        WritePreflight.RequireOnlyAttachedProcess(instance.Pid);
        CheckTrees(cancel);
        acknowledge(ChangeBoundary.Acting);

        var scriptLog = new List<string>();
        JsonNode? scriptResult = null;
        ExceptionDispatchInfo? failed = null;
        try { scriptResult = execute(scriptLog.Add); }
#pragma warning disable CA1031 // Verify retained scope even if the script throws or cooperatively cancels.
        catch (Exception error) { failed = ExceptionDispatchInfo.Capture(error); }
#pragma warning restore CA1031
        acknowledge(ChangeBoundary.Verifying);
        inputBackup.VerifyArchive(CancellationToken.None);
        outputBackup.VerifyArchive(CancellationToken.None);
        try { ClosedStepAct.RequireSession(app, ui, baseline, CancellationToken.None); }
        catch (ClosedStepAct.SessionChangedException changed)
        {
            report(new("changedDuringJob", changed.Model, changed.Message));
            throw;
        }
        CheckTrees(CancellationToken.None);
        archive["stage"] = "verified";
        archive["scriptLog"] = JsonSerializer.SerializeToNode(scriptLog, Wire);
        Save();
        if (cancel.IsCancellationRequested)
        {
            report(new("dryRunVerified", work.Path, "The independent empty-diff verification completed before reporting cancellation."));
            cancel.ThrowIfCancellationRequested();
        }
        failed?.Throw();
        return new JsonObject
        {
            ["summary"] = "Verified the packaged STEP dry run with an empty diff.",
            ["changeId"] = request.ChangeId,
            ["scriptId"] = "convert-step",
            ["packageVersion"] = plan.Package.PackageVersion,
            ["scriptSha256"] = plan.Package.ScriptSha256,
            ["manifestSha256"] = plan.Package.ManifestSha256,
            ["planHash"] = request.PlanHash,
            ["dryRun"] = true,
            ["stage"] = "verified",
            ["backupDir"] = work.Path,
            ["backupManifest"] = manifest,
            ["sourceFilesBackedUp"] = inputBackup.Entries.Count(entry => !entry.Original.IsDirectory),
            ["outputFilesBackedUp"] = outputBackup.Entries.Count(entry => !entry.Original.IsDirectory),
            ["scriptResult"] = scriptResult,
            ["scriptLog"] = JsonSerializer.SerializeToNode(scriptLog, Wire),
            ["verification"] = new JsonObject
            {
                ["expectedDiff"] = "empty",
                ["sourceFiles"] = "continuously observed existing files and compared tree",
                ["outputFiles"] = "continuously observed existing files and compared tree",
                ["namespace"] = "observed directory enumerations and compared entry fingerprints",
                ["sessionPreserved"] = true,
            },
        };

        void Save()
        {
            work.RequireCurrent();
            AtomicFile.Write(manifest, JsonSerializer.SerializeToUtf8Bytes(archive, Wire), flushToDisk: true);
        }

        void CheckTrees(CancellationToken token)
        {
            var changes = inputBackup.FindChanges(token).Concat(outputBackup.FindChanges(token)).ToList();
            CheckTimestamp(source, scope.Source, changes);
            CheckTimestamp(output, scope.Output, changes);
            changes.AddRange(observation.Verify(token).Select(finding => new JobFinding(
                finding.Kind == FileObservationFindingKind.CoverageLost ? "coverageLost" : "changedDuringJob",
                finding.Path, finding.Evidence)));
            foreach (var finding in changes)
                report(finding);
            if (changes.Count > 0)
                throw new IOException($"The packaged STEP dry run did not preserve the expected tree at '{changes[0].Path}': {changes[0].Detail}");
        }
    }

    private static Scope InspectScope(InstanceRef expected, PackageWriteBinding package, AttachedInstance instance,
        DataRoot data, CancellationToken cancel)
    {
        if (expected != new InstanceRef(instance.Pid, instance.Started))
            throw new IOException("The bound SolidWorks process generation is no longer attached.");
        var app = (ISldWorks)instance.App;
        if (!string.Equals(app.RevisionNumber(), "34.0.0", StringComparison.Ordinal))
            throw new IOException("The packaged STEP dry run is currently scoped to SolidWorks 2026 SP0.");

        var sourcePath = RequireCanonicalFolder(package.Parameters.GetProperty("sourceFolder").GetString()!);
        var outputPath = RequireCanonicalFolder(package.Parameters.GetProperty("outputFolder").GetString()!);
        var recurse = package.Parameters.GetProperty("recurse").GetBoolean();
        if (WritePreflight.Contains(sourcePath, outputPath) || WritePreflight.Contains(outputPath, sourcePath))
            throw new IOException($"Source folder '{sourcePath}' and output folder '{outputPath}' must be disjoint.");
        RequireOwnership(sourcePath, recurse);
        RequireOwnership(outputPath, recursive: true);

        using var source = OutputDirectory.Pin(sourcePath, FileObjectIdentity.ReadDirectory(sourcePath));
        using var output = OutputDirectory.Pin(outputPath, FileObjectIdentity.ReadDirectory(outputPath));
        if (source.Identity == output.Identity)
            throw new IOException("The source and output must identify independent directories.");
        var inputs = Read(source, new HashSet<FileObjectIdentity>(), recurse, IsNeutralInput, cancel);
        var destination = Read(output, Files(inputs), recursive: true, includeFile: null, cancel);
        var bytes = checked(inputs.Entries.Sum(entry => entry.Length ?? 0) + destination.Entries.Sum(entry => entry.Length ?? 0));
        WritePreflight.RequireBackupCapability(data, output.Identity, bytes);
        return new(inputs, destination, recurse);

        void RequireOwnership(string path, bool recursive)
        {
            var report = WritePreflight.Inspect(new WritePreflightRequest(expected, [], path), instance,
                data.Root, verifyClosedDependencies: false, cancel, recursive);
            if (report["unverifiedOwnership"] is JsonArray { Count: > 0 } unknown)
                throw new IOException($"Packaged STEP ownership for '{path}' is unverified: " +
                    string.Join("; ", unknown.Select(value => value!.GetValue<string>())));
        }
    }

    private static Tree Read(OutputDirectory root, IReadOnlySet<FileObjectIdentity> protectedFiles,
        bool recursive, Predicate<string>? includeFile, CancellationToken cancel)
    {
        var timestamp = Directory.GetLastWriteTimeUtc(root.Path);
        var entries = StepOutputInventory.Read(root, protectedFiles, cancel, recursive: recursive, includeFile: includeFile);
        root.RequireCurrent();
        if (timestamp != Directory.GetLastWriteTimeUtc(root.Path))
            throw new IOException($"The namespace under '{root.Path}' changed during packaged STEP preflight.");
        return new(root.Path, StepOutputInventory.Wire(root.Identity), timestamp, entries);
    }

    private static bool IsNeutralInput(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".step", StringComparison.OrdinalIgnoreCase) || extension.Equals(".stp", StringComparison.OrdinalIgnoreCase);
    }

    private static string RequireCanonicalFolder(string path)
    {
        var canonical = WritePreflight.Resolve(path);
        if (!PathIdentity.Comparer.Equals(canonical, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
            throw new IOException($"Folder '{path}' resolves through an unsupported alias.");
        return canonical;
    }

    private static IEnumerable<string> Directories(Tree tree, bool recursive) => recursive
        ? tree.Entries.Where(entry => entry.IsDirectory).Reverse().Select(entry => Path.Combine(tree.Path, entry.RelativePath)).Append(tree.Path)
        : [tree.Path];

    private static IEnumerable<string> FilePaths(Tree tree) =>
        tree.Entries.Where(entry => !entry.IsDirectory).Select(entry => Path.Combine(tree.Path, entry.RelativePath));

    private static HashSet<FileObjectIdentity> Files(Tree tree) => tree.Entries.Where(entry => !entry.IsDirectory)
        .Select(entry => ClosedStepAct.Identity(entry.Identity)).ToHashSet();

    private static void CheckTimestamp(OutputDirectory root, Tree expected, List<JobFinding> findings)
    {
        root.RequireCurrent();
        if (Directory.GetLastWriteTimeUtc(root.Path) != expected.LastWriteUtc)
            findings.Add(new("changedDuringJob", root.Path, "The root directory timestamp changed from the approved namespace."));
    }
}
