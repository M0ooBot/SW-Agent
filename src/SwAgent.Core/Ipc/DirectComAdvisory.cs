using System.Text.Json;

namespace SwAgent.Core.Ipc;

/// <summary>Metadata from one shim shell advisory. Shell input stays in the hook process.</summary>
public sealed record DirectComAdvisory(string SourceId, DateTimeOffset Time, string Client, string Tool)
{
    /// <summary>Reads a complete advisory file. Returns null for missing or malformed records.</summary>
    public static DirectComAdvisory? Read(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is 0 or > 4096)
                return null;
            using var document = JsonDocument.Parse(file);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                StringValue(root, "flag") != "direct_com" ||
                !root.TryGetProperty("time", out var timeValue) || timeValue.ValueKind != JsonValueKind.String ||
                !timeValue.TryGetDateTimeOffset(out var time) ||
                StringValue(root, "client") is not ("claude-code" or "codex") ||
                StringValue(root, "tool") is not ("Bash" or "PowerShell"))
                return null;

            return new DirectComAdvisory(Path.GetFileNameWithoutExtension(path), time, StringValue(root, "client")!, StringValue(root, "tool")!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? StringValue(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
