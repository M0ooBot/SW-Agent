using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace SwAgent.Host.Verification;

/// <summary>
/// Debug-only stage marks for the verified read path (SPEC/11 S0a). When the worker's environment names a file in
/// <c>SWAGENT_READ_STAGE_TRACE</c>, each mark appends one JSON line (UTC time, stage, detail) and closes the file, so
/// the last line names the step that was running when SolidWorks or the worker died. Release builds drop every call.
/// </summary>
internal static class ReadStageTrace
{
    private const string Variable = "SWAGENT_READ_STAGE_TRACE";
    private static readonly object Gate = new();
    private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Conditional("DEBUG")]
    internal static void Mark(string stage, string? detail = null)
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } path || !Path.IsPathFullyQualified(path))
            return;
        var line = new JsonObject
        {
            ["t"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["stage"] = stage,
            ["detail"] = detail,
        }.ToJsonString() + "\n";
        lock (Gate)
        {
            try { File.AppendAllText(path, line, NoBom); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
