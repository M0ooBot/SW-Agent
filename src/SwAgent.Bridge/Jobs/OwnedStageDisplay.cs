using System.Text.RegularExpressions;

namespace SwAgent.Bridge.Jobs;

internal static partial class OwnedStageDisplay
{
    internal static string Label(string stage) => CapitalBoundary().Replace(stage, " $1").ToLowerInvariant();

    [GeneratedRegex("([A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex CapitalBoundary();
}