using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The pinned parent and leaf of one native file in an approved file set.</summary>
public sealed record WriteNativeFile(string OutputFolder, WriteFileIdentity OutputIdentity, string FileName)
{
    /// <summary>The file's approved absolute path.</summary>
    [JsonIgnore]
    public string Destination => Path.Combine(OutputFolder, FileName);

    internal bool Valid() => !string.IsNullOrWhiteSpace(OutputFolder) && Path.IsPathFullyQualified(OutputFolder) &&
        ClosedStepPlan.IsIdentity(OutputIdentity) && ClosedStepPlan.IsPartLeaf(FileName);

    internal static void ValidateSet(IReadOnlyList<WriteNativeFile>? files, WriteNativeFile first)
    {
        if (files is not { Count: >= 2 } || files[0] != first ||
            files.Any(file => file is null || !file.Valid() || file.OutputIdentity.Volume != first.OutputIdentity.Volume) ||
            files.Select(file => file.Destination).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count ||
            files.Select(file => (file.OutputIdentity, file.FileName.ToUpperInvariant())).Distinct().Count() != files.Count)
            throw new ArgumentException("The approved native file set needs distinct local target paths on the same volume.");
    }
}

/// <summary>Approved locator for the durable child manifests of a native batch.</summary>
public sealed record WriteNativeFileSet(string PlanHash, IReadOnlyList<WriteNativeFile> Files)
{
    internal void Validate(WriteNativeFile first)
    {
        if (PlanHash is not { Length: 64 } || !PlanHash.All(char.IsAsciiHexDigit))
            throw new ArgumentException("The original native batch plan digest is missing.");
        WriteNativeFile.ValidateSet(Files, first);
    }
}
