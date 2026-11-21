using System.Globalization;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The saved and available writer versions reported by SolidWorks.</summary>
public readonly record struct NativePartVersion(int Saved, int Latest)
{
    /// <summary>Whether no write is required for the current writer version.</summary>
    [JsonIgnore]
    public bool IsCurrent => Saved == Latest;

    /// <summary>Parses the most recent entry of a verified SolidWorks version history.</summary>
    public static NativePartVersion Read(string[] history, int latest)
    {
        if (latest <= 0 || history is not [.., var last] || string.IsNullOrWhiteSpace(last))
            throw new ArgumentException("SolidWorks did not return a usable native-file version history.");
        var index = last.IndexOf('[');
        var number = index < 0 ? last.AsSpan().Trim() : last.AsSpan(0, index).Trim();
        if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var saved) || saved <= 0 || saved > latest)
            throw new ArgumentException("The saved SolidWorks file version is unknown or newer than this writer.");
        return new(saved, latest);
    }
}
