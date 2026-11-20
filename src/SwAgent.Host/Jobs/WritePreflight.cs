using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Inspect the supported closed export scope on the already attached SolidWorks STA.</summary>
internal static class WritePreflight
{
    internal sealed record OutputEntry(string Path, bool Directory, FileObjectIdentity Identity, long? Length, DateTime LastWriteUtc);

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    internal static JsonObject Inspect(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, CancellationToken cancel) => Inspect(request, instance, dataRoot, verifyClosedDependencies: true, cancel);

    internal static JsonObject Inspect(WritePreflightRequest request, AttachedInstance instance,
        string dataRoot, bool verifyClosedDependencies, CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        var host = new SldWorksHiddenDocHost(app, instance.Pid, instance.Started);
        var otherProcesses = OtherProcesses(instance.Pid);
        if (InteractivePrecheck.FindBusy(app, instance.Pid) is { } busy)
            throw new IOException($"SolidWorks cannot be inspected right now: {busy}");
        var loaded = host.OpenDocuments();

        cancel.ThrowIfCancellationRequested();
        var output = Resolve(request.OutputFolder);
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
            var path = Resolve(requested);
            if (!string.Equals(Path.GetExtension(path), ".sldprt", StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Target '{path}' did not resolve to a SolidWorks part.");
            if (Contains(output, path) || Contains(protectedRoot, path))
                throw new IOException($"Target '{path}' intersects the output folder or SW-Agent data root.");
            var identity = FileObjectIdentity.Read(path);
            targetPaths.Add(path);
            targetIdentities.Add(identity);
            targets.Add(new JsonObject { ["path"] = path, ["identity"] = JsonSerializer.SerializeToNode(identity, Wire) });
        }

        var existingOutput = Inventory(output, targetIdentities, cancel);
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
        return new JsonObject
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
                throw new IOException(loadedBy is null ? $"'{canonical}' is open in SolidWorks." : $"'{canonical}' is loaded by '{loadedBy}'.");
            if (!string.Equals(Path.GetExtension(canonical), ".sldprt", StringComparison.OrdinalIgnoreCase))
                unverified.Add($"'{canonical}': suppressed, lightweight or other indirect ownership was not inspected.");
        }
    }

    internal static IReadOnlyList<OutputEntry> Inventory(string root, IReadOnlySet<FileObjectIdentity> protectedFiles,
        CancellationToken cancel)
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
                    folders.Push(canonical);
                }
                else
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

    private static string Resolve(string path)
    {
        var resolved = PathCanonicalizer.Windows.ResolveForGate(path);
        if (!resolved.Complete)
            throw new IOException($"Cannot establish the identity of '{path}' at '{resolved.Unreachable}': {resolved.Problem}");
        return Path.TrimEndingDirectorySeparator(resolved.Path);
    }

    private static bool Contains(string directory, string path) => PathIdentity.Comparer.Equals(directory, path) ||
        path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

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
