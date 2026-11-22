using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>The exact native file objects the private study worker may open under its current verified capture.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyPeerScope(InstanceRef Instance, IReadOnlyList<StudyPeerFile> Files)
{
    /// <summary>The bridge-published scope of the private study process.</summary>
    public const string FileName = "study-open-scope.json";

    /// <summary>Reads and validates a bridge-published scope.</summary>
    public static StudyPeerScope? Read(string path)
    {
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 256 * 1024)
                throw new JsonException("The private study scope exceeds its size limit.");
            var scope = JsonSerializer.Deserialize(file, StudyPeerScopeJson.Default.StudyPeerScope);
            if (scope?.Instance is not { Pid: > 0, Start: var started } || started == default ||
                scope.Files is not { Count: 0 or 3 } || scope.Files.Any(value => value is null || value.Identity is null ||
                    value.Identity.Volume == 0 || value.Identity.Low == 0 && value.Identity.High == 0 || !Path.IsPathFullyQualified(value.Path)) ||
                scope.Files.Select(value => value.Path).Distinct(PathIdentity.Comparer).Count() != scope.Files.Count ||
                scope.Files.Select(value => value.Identity).Distinct().Count() != scope.Files.Count)
                throw new JsonException("The private study scope is invalid.");
            return scope;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Publishes the complete proof before its study worker can open any file.</summary>
    public void Publish(string path) => AtomicFile.Write(path,
        JsonSerializer.SerializeToUtf8Bytes(this, StudyPeerScopeJson.Default.StudyPeerScope));
}

/// <summary>A captured native file path and physical identity.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StudyPeerFile(string Path, WriteFileIdentity Identity);

[JsonSerializable(typeof(StudyPeerScope))]
internal sealed partial class StudyPeerScopeJson : JsonSerializerContext;
