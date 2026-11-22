using System.IO;
using System.Text.Json;

namespace SwAgent.Bridge.Timing;

internal sealed record MonitorSettings(
    int SlowSolidWorksMs = 2_000,
    int BigResultTokens = 5_000,
    int RepeatedReads = 3,
    int SmallStepMinimumCalls = 5,
    double IdleToToolRatio = 3,
    int FailedAttempts = 3,
    int QueueWaitMs = 1_000,
    int ConfirmationWaitMs = 30_000,
    bool DirectComEnabled = true)
{
    public static MonitorSettings Read(string path, IBridgeLog log)
    {
        var defaults = new MonitorSettings();
        try
        {
            using var file = File.OpenRead(path);
            using var document = JsonDocument.Parse(file);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("schema", out var schema) && (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1))
                throw new JsonException("Expected a schema 1 monitor settings object.");

            return new MonitorSettings(
                Number("slowSolidWorksMs", defaults.SlowSolidWorksMs, 0),
                Number("bigResultTokens", defaults.BigResultTokens, 0),
                Number("repeatedReads", defaults.RepeatedReads, 1),
                Number("smallStepMinimumCalls", defaults.SmallStepMinimumCalls, 1),
                Ratio(),
                Number("failedAttempts", defaults.FailedAttempts, 1),
                Number("queueWaitMs", defaults.QueueWaitMs, 0),
                Number("confirmationWaitMs", defaults.ConfirmationWaitMs, 0),
                Boolean("directComEnabled", defaults.DirectComEnabled));

            int Number(string name, int fallback, int minimum)
            {
                if (!root.TryGetProperty(name, out var property))
                    return fallback;
                if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number) && number >= minimum)
                    return number;
                log.Event("monitor.invalidSetting", name);
                return fallback;
            }

            double Ratio()
            {
                const string name = "idleToToolRatio";
                if (!root.TryGetProperty(name, out var property))
                    return defaults.IdleToToolRatio;
                if (property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0)
                    return number;
                log.Event("monitor.invalidSetting", name);
                return defaults.IdleToToolRatio;
            }

            bool Boolean(string name, bool fallback)
            {
                if (!root.TryGetProperty(name, out var property))
                    return fallback;
                if (property.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    return property.GetBoolean();
                log.Event("monitor.invalidSetting", name);
                return fallback;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return defaults;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Event("monitor.settingsUnavailable", ex.GetType().Name);
            return defaults;
        }
    }
}
