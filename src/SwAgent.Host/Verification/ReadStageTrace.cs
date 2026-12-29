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

    // A folder, for the live checks: see Park.
    private const string ParkVariable = "SWAGENT_READ_STAGE_PARK";
    private static readonly object Gate = new();

    [Conditional("DEBUG")]
    internal static void Mark(string stage, string? detail = null)
    {
        Park(stage, detail);
        Append(stage, detail);
    }

    private static void Append(string stage, string? detail)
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
            try { File.AppendAllText(path, line, Encoding.UTF8); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    // While the folder's "park" file reads "stage" or "stage|part of the detail", the read stops at that mark: the file is renamed to
    // "parked" and the read goes on when that is removed (or after twelve minutes). A live check changes the session meanwhile. The wait
    // pumps COM calls, so SolidWorks' notices arrive as they would during a call of the read's own.
    private static void Park(string stage, string? detail)
    {
        if (Environment.GetEnvironmentVariable(ParkVariable) is not { Length: > 0 } folder || !Path.IsPathFullyQualified(folder))
            return;
        try
        {
            var request = Path.Combine(folder, "park");
            if (!File.Exists(request))
                return;
            var wanted = File.ReadAllText(request).Trim().Split('|', 2);
            if (wanted[0] != stage || wanted.Length == 2 && !(detail ?? "").Contains(wanted[1], StringComparison.OrdinalIgnoreCase))
                return;
            var parked = Path.Combine(folder, "parked");
            File.Move(request, parked, overwrite: true);
            using var never = new ManualResetEvent(false);
            var clock = Stopwatch.StartNew();
            while (File.Exists(parked) && clock.Elapsed < TimeSpan.FromMinutes(12))
                _ = never.WaitOne(20);
            Append("park.released", stage);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
