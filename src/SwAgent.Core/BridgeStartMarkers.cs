using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace SwAgent.Core;

/// <summary>
/// The two files in the data root that tell shims not to start the bridge (SPEC/02 §11.3, §11.6):
/// <c>quit-by-user.json</c> (<c>{at}</c>), written by tray Quit, and <c>start-failed.json</c>
/// (<c>{at, reason}</c>), written by a bridge that could not start. Every bridge start deletes both.
/// Written through <see cref="AtomicFile"/>, so a reader never sees half a file; read without throwing. Their
/// paths are <see cref="DataRoot.QuitByUserPath"/> and <see cref="DataRoot.StartFailedPath"/>.
/// </summary>
public static class BridgeStartMarkers
{
    /// <summary>How long a failed start keeps shims from starting the bridge again (SPEC/02 §11.6).</summary>
    public static readonly TimeSpan StartFailedHold = TimeSpan.FromMinutes(10);

    /// <summary>Writes <c>quit-by-user.json</c>.</summary>
    /// <param name="path">The file (<see cref="DataRoot.QuitByUserPath"/>).</param>
    /// <param name="at">When the user quit.</param>
    /// <exception cref="IOException">The file could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The file could not be written.</exception>
    public static void WriteQuitByUser(string path, DateTimeOffset at) => WriteAtomically(path, w =>
    {
        w.WriteStartObject();
        w.WriteString("at", at.ToString("O", CultureInfo.InvariantCulture));
        w.WriteEndObject();
    });

    /// <summary>Writes <c>start-failed.json</c>.</summary>
    /// <param name="path">The file (<see cref="DataRoot.StartFailedPath"/>).</param>
    /// <param name="at">When the start failed.</param>
    /// <param name="reason">Why, one line for the agent.</param>
    /// <exception cref="IOException">The file could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The file could not be written.</exception>
    public static void WriteStartFailed(string path, DateTimeOffset at, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        WriteAtomically(path, w =>
        {
            w.WriteStartObject();
            w.WriteString("at", at.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("reason", reason);
            w.WriteEndObject();
        });
    }

    /// <summary>Reads <c>start-failed.json</c>.</summary>
    /// <param name="path">The file.</param>
    /// <returns>When and why, or null when there is no file. A file that cannot be read or parsed counts as written at its last write time, with a reason saying so.</returns>
    public static StartFailure? ReadStartFailed(string path)
    {
        byte[] bytes;
        DateTimeOffset written;
        try
        {
            if (!File.Exists(path))
                return null;
            written = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
                && root.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(reason.GetString()))
                return new StartFailure(when, reason.GetString()!);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // falls through to the file's own time
        }
        return new StartFailure(written, "the reason could not be read from " + Path.GetFileName(path));
    }

    /// <summary>Deletes a marker file if it is there; never throws.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Null when deleted or absent; else why not.</returns>
    public static string? TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    private static void WriteAtomically(string path, Action<Utf8JsonWriter> write)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = ResultJson.Options.Encoder }))
            write(writer);
        AtomicFile.Write(path, buffer.WrittenSpan);
    }
}

/// <summary>What <c>start-failed.json</c> says.</summary>
/// <param name="At">When the start failed.</param>
/// <param name="Reason">Why.</param>
public sealed record StartFailure(DateTimeOffset At, string Reason)
{
    /// <summary>Whether it still holds shims back at <paramref name="now"/> (under <see cref="BridgeStartMarkers.StartFailedHold"/> old).</summary>
    /// <param name="now">The time now.</param>
    /// <returns>True while it holds.</returns>
    public bool HoldsAt(DateTimeOffset now) => now - At < BridgeStartMarkers.StartFailedHold;
}
