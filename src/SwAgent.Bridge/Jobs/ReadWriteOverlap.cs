using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Jobs;

/// <summary>The active write scope observed when a model read entered the bridge.</summary>
internal sealed record ReadWriteOverlap(string ChangeId, string Stage, string Scope)
{
    internal JsonObject ToJson() => new() { ["changeId"] = ChangeId, ["stage"] = Stage, ["scope"] = Scope };

    internal static ReadWriteOverlap? Capture(ChangeHistory changes, IReadOnlyList<string>? readPaths)
    {
        if (changes.SlotStatus is null)
            return null;

        ChangeRecord? write;
        try { write = changes.Active(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return changes.SlotStatus is { } held ? new(held.ChangeId, held.Stage, "unknown") : null;
        }
        if (write is null)
            return null;

        var stage = ChangeHistory.StageName(write.Stage);
        if (readPaths is null || !TryReadScope(write.Request, out var files, out var folders))
            return new(write.Id, stage, "unknown");
        if (write.Approval is { } approval && Property(Property(approval, "plan"), "nativeClosure") is { ValueKind: JsonValueKind.Object } closure)
        {
            if (Property(closure, "members") is not { ValueKind: JsonValueKind.Array } members)
                return new(write.Id, stage, "unknown");
            foreach (var member in members.EnumerateArray())
            {
                if (Text(Property(member, "path")) is not { } path)
                    return new(write.Id, stage, "unknown");
                files.Add(path);
            }
        }

        return readPaths.Any(read => files.Contains(read) || folders.Any(folder => folder.Contains(read)))
            ? new(write.Id, stage, "declared") : null;
    }

    private static bool TryReadScope(JsonElement request, out HashSet<string> files, out List<Folder> folders)
    {
        files = new(PathIdentity.Comparer);
        folders = [];
        if (Property(request, "scope") is not { ValueKind: JsonValueKind.Object } scope)
            return false;

        if (Text(Property(Property(scope, "edit"), "target")) is { } livePart)
        {
            files.Add(livePart);
            return true;
        }

        if (Property(scope, "targets") is { ValueKind: JsonValueKind.Array } targets)
        {
            foreach (var path in targets.EnumerateArray())
                if (Text(path) is { } file)
                    files.Add(file);
            if (Text(Property(scope, "neutralSource")) is { } neutralSource)
                files.Add(neutralSource);
            if (Text(Property(scope, "effect")) is "edits-open-document" or "modifies-models")
                return true;
            if (Property(scope, "nativeEdit").ValueKind == JsonValueKind.Object)
                return files.Count > 0;
            if (Text(Property(scope, "outputFolder")) is not { } output)
                return false;
            folders.Add(new(output, Recursive: true));
            return true;
        }

        if (Property(scope, "package") is { ValueKind: JsonValueKind.Object } package)
        {
            var parameters = Property(package, "parameters");
            if (Text(Property(parameters, "sourceFolder")) is not { } source ||
                Text(Property(parameters, "outputFolder")) is not { } output)
                return false;
            folders.Add(new(source, Recursive: Property(parameters, "recurse").ValueKind == JsonValueKind.True));
            folders.Add(new(output, Recursive: true));
            return true;
        }

        if (Property(scope, "nativeBatch") is { ValueKind: JsonValueKind.Object } batch)
        {
            if (Property(batch, "files") is not { ValueKind: JsonValueKind.Array } members)
                return false;
            foreach (var member in members.EnumerateArray())
            {
                if (!ReadDestination(member, out var parent, out var leaf))
                    return false;
                files.Add(Path.Combine(parent, leaf));
            }
            return files.Count > 0;
        }

        if (!ReadDestination(scope, out var folder, out var name))
            return false;
        if (Property(scope, "nativePart").ValueKind == JsonValueKind.True)
            files.Add(Path.Combine(folder, name));
        else
            folders.Add(new(folder, Recursive: true));
        return true;
    }

    private static bool ReadDestination(JsonElement scope, out string parent, out string leaf)
    {
        parent = Text(Property(scope, "outputFolder")) ?? "";
        leaf = Text(Property(scope, "fileName")) ?? "";
        return parent.Length != 0 && leaf.Length != 0;
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private sealed record Folder(string Root, bool Recursive)
    {
        internal bool Contains(string file)
        {
            if (PathIdentity.Comparer.Equals(Root, file))
                return true;
            if (!Recursive)
                return PathIdentity.Comparer.Equals(Root, Path.GetDirectoryName(file));
            return file.StartsWith(Path.EndsInDirectorySeparator(Root) ? Root : Root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
        }
    }
}
