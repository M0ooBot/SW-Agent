using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Inspect the supported closed export scope on the already attached SolidWorks STA.</summary>
internal static class WritePreflight
{
    internal sealed class BusyException(string message) : IOException(message);

    internal sealed record OutputEntry(string Path, bool Directory, FileObjectIdentity Identity, long? Length, DateTime LastWriteUtc);

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    internal static void RequireUpgradeTargetsClosed(IReadOnlyList<string> targets, AttachedInstance instance, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new BusyException($"SolidWorks cannot be inspected right now: {busy}");
        var paths = targets.Select(path => ResolveDeclaredPath(path, "Target")).ToHashSet(PathIdentity.Comparer);
        var identities = paths.Select(FileObjectIdentity.Read).ToHashSet();
        var documents = host.OpenDocuments();
        foreach (var row in documents.Where(row => row.Visible))
            Check(row.Path, holder: null);
        foreach (var (held, holder) in host.ReferencedByVisibleDocuments())
            Check(held, holder);
        foreach (var row in documents.Where(row => !row.Visible))
            Check(row.Path, holder: null);
        if (!host.OpenDocuments().SequenceEqual(documents))
            throw new IOException("The SolidWorks inventory changed during upgrade target inspection.");
        if (OtherProcesses(instance.Pid) is { Length: > 0 } others)
            throw new IOException("Cannot establish ownership of the upgrade targets in other SolidWorks processes: " +
                string.Join(", ", others) + ".");

        void Check(string path, string? holder)
        {
            cancel.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(path))
                return;
            var canonical = Resolve(path);
            if (paths.Contains(canonical) || (File.Exists(canonical) && identities.Contains(FileObjectIdentity.Read(canonical))))
                throw LoadedTarget(canonical, holder);
        }
    }

    internal static JsonObject Inspect(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, CancellationToken cancel) => Inspect(request, instance, dataRoot, verifyClosedDependencies: true, cancel);

    internal static JsonObject Inspect(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, bool verifyClosedDependencies, CancellationToken cancel, bool recursive = true)
    {
        var app = (ISldWorks)instance.App;
        var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
        var otherProcesses = OtherProcesses(instance.Pid);
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new BusyException($"SolidWorks cannot be inspected right now: {busy}");
        var loaded = host.OpenDocuments();

        cancel.ThrowIfCancellationRequested();
        var output = ResolveDeclaredPath(request.OutputFolder, "Output folder");
        var protectedRoot = Resolve(dataRoot);
        if (Contains(output, protectedRoot) || Contains(protectedRoot, output))
            throw new IOException($"Output folder '{output}' intersects the SW-Agent data root.");
        var outputIdentity = FileObjectIdentity.ReadDirectory(output);
        var targets = new JsonArray();
        var targetPaths = new HashSet<string>(PathIdentity.Comparer);
        var targetIdentities = new HashSet<FileObjectIdentity>();
        foreach (var requested in request.Targets)
        {
            cancel.ThrowIfCancellationRequested();
            var path = ResolveDeclaredPath(requested, "Target");
            if (!string.Equals(Path.GetExtension(path), ".sldprt", StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Target '{path}' did not resolve to a SolidWorks part.");
            if ((request.NativeEdit is null && Contains(output, path)) || Contains(protectedRoot, path))
                throw new IOException($"Target '{path}' intersects the output folder or SW-Agent data root.");
            var identity = FileObjectIdentity.Read(path);
            targetPaths.Add(path);
            targetIdentities.Add(identity);
            targets.Add(new JsonObject { ["path"] = path, ["identity"] = JsonSerializer.SerializeToNode(identity, Wire) });
        }

        var existingOutput = request.NativeEdit is null ? Inventory(output, targetIdentities, cancel, recursive) : [];
        var affectedFiles = existingOutput.Where(entry => !entry.Directory).Select(entry => entry.Identity)
            .Concat(targetIdentities).ToHashSet();
        var unverified = new JsonArray();
        foreach (var other in otherProcesses)
            unverified.Add($"SolidWorks PID {other}: document ownership was not inspected.");
        foreach (var row in loaded)
            CheckLoaded(row.Path, row.Title, loadedBy: null);
        foreach (var (held, holder) in host.ReferencedByVisibleDocuments())
            CheckLoaded(held, held, holder);

        foreach (var path in targetPaths)
        {
            cancel.ThrowIfCancellationRequested();
            if (verifyClosedDependencies)
                RequireClosedIndependentPart(app, path);
            if (!targetIdentities.Contains(FileObjectIdentity.Read(path)))
                throw new IOException($"Target '{path}' changed its physical identity during preflight.");
        }

        cancel.ThrowIfCancellationRequested();
        if (FileObjectIdentity.ReadDirectory(output) != outputIdentity)
            throw new IOException($"Output folder '{output}' changed its physical identity during preflight.");
        if (!OtherProcesses(instance.Pid).SequenceEqual(otherProcesses) || !host.OpenDocuments().SequenceEqual(loaded))
            throw new IOException("The SolidWorks inventory changed during the preflight.");
        var report = new JsonObject
        {
            ["summary"] = "Inspected the closed export scope.",
            ["outputFolder"] = output,
            ["outputIdentity"] = JsonSerializer.SerializeToNode(outputIdentity, Wire),
            ["targets"] = targets,
            ["existingOutput"] = JsonSerializer.SerializeToNode(existingOutput, Wire),
            ["unverifiedOwnership"] = unverified,
            ["solidWorksPid"] = instance.Pid,
            ["solidWorksStarted"] = instance.Started,
        };
        if (request.StepFileName is { } leaf)
        {
            if (unverified.Count != 0)
                throw new IOException("Closed STEP preflight could not establish ownership: " + string.Join("; ", unverified.Select(item => item!.GetValue<string>())));
            var source = targetPaths.Single();
            var stepInputs = request.NativeEdit is null
                ? ReadStepInputs(source, targetIdentities.Single(), output, outputIdentity, leaf, existingOutput, cancel)
                : ReadNativeInputs(source, targetIdentities.Single(), output, outputIdentity, leaf, cancel);
            var backupBytes = request.NativeEdit is null
                ? checked(stepInputs.SourceState.Length +
                    (stepInputs.OutputTree?.Sum(entry => entry.Length ?? 0) ?? stepInputs.ExistingOutput?.Length ?? 0))
                : checked(stepInputs.SourceState.Length * 3);
            RequireBackupCapability(new DataRoot(dataRoot), outputIdentity, backupBytes);
            report["closedStepInputs"] = stepInputs.ToJson();
            if (!OtherProcesses(instance.Pid).SequenceEqual(otherProcesses) || !host.OpenDocuments().SequenceEqual(loaded))
                throw new IOException("The SolidWorks inventory changed while reading export fingerprints.");
        }
        return report;

        void CheckLoaded(string path, string title, string? loadedBy)
        {
            cancel.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(path))
            {
                unverified.Add($"'{title}' has no saved path; its complete reference ownership was not inspected.");
                return;
            }
            var canonical = Resolve(path);
            var affected = targetPaths.Contains(canonical) || Contains(output, canonical);
            if (!affected && File.Exists(canonical))
            {
                try { affected = affectedFiles.Contains(FileObjectIdentity.Read(canonical)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    unverified.Add($"'{canonical}': physical identity of the associated open document was not established.");
                }
            }
            if (affected)
                throw LoadedTarget(canonical, loadedBy);
            if (!string.Equals(Path.GetExtension(canonical), ".sldprt", StringComparison.OrdinalIgnoreCase))
                unverified.Add($"'{canonical}': suppressed, lightweight or other indirect ownership was not inspected.");
        }
    }

    private static IOException LoadedTarget(string candidate, string? holder) => new(holder is null
        ? $"'{candidate}' is open in SolidWorks. Close it first."
        : $"'{candidate}' is loaded by '{holder}'. Close the owning document first.");

    private static ClosedStepInputs ReadNativeInputs(string source, FileObjectIdentity expected,
        string parent, FileObjectIdentity parentIdentity, string leaf, CancellationToken cancel)
    {
        using var directory = OutputDirectory.Pin(parent, parentIdentity);
        using var observation = FileWriteObservation.Arm([source], cancel);
        observation.CaptureBaseline(cancel);
        using var file = directory.OpenForBackup(leaf);
        if (file.State.Identity != expected || observation.Verify(cancel).Count != 0)
            throw new IOException($"The closed model '{source}' changed during native write preflight.");
        var state = new WriteFileState(StepOutputInventory.Wire(expected), file.State.Length, file.State.Sha256);
        return new(source, state, parent, StepOutputInventory.Wire(parentIdentity), leaf, state, null);
    }

    internal static void RequireBackupCapability(DataRoot data, FileObjectIdentity output, long backupBytes)
    {
        using var root = PinBackupPath(data.Root);
        using var backups = BackupDirectoryExists(data.BackupsDir) ? PinBackupPath(data.BackupsDir) : null;
        var backupParent = backups ?? root;
        if (backupParent.Identity.Volume != output.Volume)
            throw new IOException("The STEP output and private backup root must identify locations on the same volume.");
        var drive = new DriveInfo(Path.GetPathRoot(backupParent.Path)!);
        if (backupBytes > drive.AvailableFreeSpace / 2)
            throw new IOException("The private backup volume does not have twice the expected backup size free.");
    }

    private static OutputDirectory PinBackupPath(string path)
    {
        try
        {
            return OutputDirectory.Pin(path, FileObjectIdentity.ReadDirectory(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new IOException($"Cannot securely pin the private backup path '{path}': {error.Message}", error);
        }
    }

    private static bool BackupDirectoryExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Cannot inspect the private backup path '{path}': {error.Message}", error);
        }
    }

    private static ClosedStepInputs ReadStepInputs(string source, FileObjectIdentity sourceIdentity,
        string output, FileObjectIdentity outputIdentity, string leaf, IReadOnlyList<OutputEntry> inventory, CancellationToken cancel)
    {
        var destination = Path.Combine(output, leaf);
        if (inventory.Any(entry => entry.Directory && PathIdentity.Comparer.Equals(destination, entry.Path)))
            throw new IOException($"The selected STEP destination is an existing directory: {destination}");
        using var pinnedOutput = OutputDirectory.Pin(output, outputIdentity);
        using var observed = FileWriteObservation.Arm(inventory.Where(entry => !entry.Directory)
            .Select(entry => entry.Path).Prepend(source), cancel);
        observed.CaptureBaseline(cancel);
        var sourceState = FileFingerprint.Read(source);
        if (sourceState.Identity != sourceIdentity)
            throw new IOException($"The source changed physical identity during preflight: {source}");
        var protectedFiles = new HashSet<FileObjectIdentity> { sourceIdentity };
        var tree = StepOutputInventory.Read(pinnedOutput, protectedFiles, cancel);
        var existing = tree.SingleOrDefault(entry => PathIdentity.Comparer.Equals(entry.RelativePath, leaf));
        if (!Inventory(output, protectedFiles, cancel).SequenceEqual(inventory))
            throw new IOException($"The output inventory changed before {destination} could be approved.");
        var findings = observed.Verify(cancel);
        if (findings.Count != 0)
            throw new IOException("The approved file fingerprints could not be established: " +
                string.Join("; ", findings.Select(finding => $"{finding.Path} ({finding.Evidence})")));
        return new(source, new(StepOutputInventory.Wire(sourceIdentity), sourceState.Length, sourceState.Sha256),
            output, StepOutputInventory.Wire(outputIdentity), leaf,
            existing is null ? null : new(existing.Identity, existing.Length!.Value, existing.Sha256!), tree);
    }

    internal static IReadOnlyList<OutputEntry> Inventory(string root, IReadOnlySet<FileObjectIdentity> protectedFiles,
        CancellationToken cancel, bool recursive = true, Predicate<string>? includeFile = null)
    {
        var rootAttributes = File.GetAttributes(root);
        if ((rootAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"Output root '{root}' must be an existing ordinary directory.");
        var result = new List<OutputEntry>();
        var folders = new Stack<string>();
        var canonicalPaths = new HashSet<string>(PathIdentity.Comparer) { root };
        var fileObjects = new HashSet<FileObjectIdentity>();
        folders.Push(root);
        while (folders.TryPop(out var folder))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                cancel.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Output entry '{path}' is a reparse point.");
                var canonical = Resolve(path);
                if (!Contains(root, canonical) || !PathIdentity.Comparer.Equals(canonical, path) || !canonicalPaths.Add(canonical))
                    throw new IOException($"Output entry '{path}' resolves to an unsupported alias or escapes its output root.");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    result.Add(new(canonical, true, FileObjectIdentity.ReadDirectory(canonical), null, Directory.GetLastWriteTimeUtc(canonical)));
                    if (recursive)
                        folders.Push(canonical);
                }
                else if (includeFile?.Invoke(canonical) != false)
                {
                    var identity = FileObjectIdentity.Read(canonical);
                    if (protectedFiles.Contains(identity) || !fileObjects.Add(identity))
                        throw new IOException($"Output file '{canonical}' is a physical alias of a protected source or another output.");
                    var file = new FileInfo(canonical);
                    var entry = new OutputEntry(canonical, false, identity, file.Length, file.LastWriteTimeUtc);
                    if (FileObjectIdentity.Read(canonical) != identity)
                        throw new IOException($"Output file '{canonical}' changed its physical identity during preflight.");
                    result.Add(entry);
                }
            }
        }
        return [.. result.OrderBy(entry => entry.Path, PathIdentity.Comparer)];
    }

    private static void RequireClosedIndependentPart(ISldWorks app, string path)
    {
        // The exclusive access probe is read access only. Release it before SolidWorks reads the dependency table.
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
        foreach (var search in new[] { false, true })
        {
            var references = app.GetDocumentDependencies2(path, true, search, false);
            if (references is not null && references is not string[] { Length: 0 } && references is not object[] { Length: 0 })
                throw new IOException($"Target '{path}' has external dependencies or an unreadable dependency inventory.");
        }
    }

    internal static string Resolve(string path)
    {
        var resolved = PathCanonicalizer.Windows.ResolveForGate(path);
        if (!resolved.Complete)
            throw new IOException($"Cannot establish the identity of '{path}' at '{resolved.Unreachable}': {resolved.Problem}");
        return Path.TrimEndingDirectorySeparator(resolved.Path);
    }

    internal static string ResolveDeclaredPath(string path, string role)
    {
        var resolved = Resolve(path);
        if (!PathIdentity.Comparer.Equals(resolved, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
            throw new IOException($"{role} '{path}' resolves through an unsupported alias to '{resolved}'.");
        return resolved;
    }

    internal static bool Contains(string directory, string path) => PathIdentity.Comparer.Equals(directory, path) ||
        path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    internal static void RequireOnlyAttachedProcess(int pid)
    {
        if (OtherProcesses(pid).Length != 0)
            throw new IOException("Another SolidWorks process was detected immediately before publication.");
    }

    private static int[] OtherProcesses(int pid)
    {
        var processes = Process.GetProcessesByName(InstanceScanner.ProcessName);
        try
        {
            var ids = processes.Select(process => process.Id).Order().ToArray();
            if (!ids.Contains(pid))
                throw new IOException($"The attached SolidWorks process (PID {pid}) could not be confirmed.");
            return [.. ids.Where(id => id != pid)];
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }
}
