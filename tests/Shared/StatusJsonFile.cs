using System.Text.Json.Nodes;

namespace SwAgent.Tests.Shared;

/// <summary>
/// Reads the bridge's <c>status.json</c> the way any reader must (SPEC/02 §12.2): the bridge writes a temporary file and
/// moves it over the old one (<c>File.Move(..., overwrite: true)</c>), and a read racing that replace on Windows fails
/// with a sharing violation (<see cref="IOException"/>) or access denied (<see cref="UnauthorizedAccessException"/>),
/// as the bridge's own writer allows for. Linked into each test project that reads the file.
/// </summary>
internal static class StatusJsonFile
{
    /// <summary>The file's text, or null while it is missing or being replaced.</summary>
    public static string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (IsBeingReplaced(ex))
        {
            return null;
        }
    }

    /// <summary>The file parsed, or null while it is missing or being replaced.</summary>
    public static JsonNode? Read(string path) => ReadText(path) is { } text ? JsonNode.Parse(text) : null;

    /// <summary>Whether a read failed only because the file is being replaced this moment.</summary>
    public static bool IsBeingReplaced(Exception ex) => ex is IOException or UnauthorizedAccessException;
}
