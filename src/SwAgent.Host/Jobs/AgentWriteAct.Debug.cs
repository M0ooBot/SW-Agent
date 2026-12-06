#if DEBUG
using System.Runtime.InteropServices;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    private void TraceFixtureCreation(string stage)
    {
        if (_plan.Route == AgentWritePlan.CreateAssembly &&
            _plan.Request.Purpose.StartsWith("U2 assembly ", StringComparison.Ordinal) &&
            Path.GetFileName(data.Root).StartsWith("SwAgentData-e3saveset", StringComparison.Ordinal))
            checkpointPhase?.Invoke("U2 assembly fixture: " + stage);
    }

    private void TraceAssemblyEquationFixture(ModelDoc2 model, AgentAssemblySnapshot before, AgentAssemblySnapshot after,
        AssemblyObjectSet created, string path)
    {
        if (!MatchesAssemblyEquationEvidenceFixture(data.Instance, data.Root,
                System.Environment.GetEnvironmentVariable("SW_AGENT_TEST_ASSEMBLY_EQUATION_EVIDENCE")) ||
            path.Length != 0 || created.Components is not [var gear])
            return;
        var output = Path.Combine(@"C:\SwAgentSpikes", data.Instance!, "out");
        if (!InOutput(gear, "W.sldprt") ||
            !before.Components.Any(item => InOutput(item, "P.sldprt")) ||
            !before.Components.Any(item => InOutput(item, "Layout.sldprt")))
            return;

        bool InOutput(AssemblyOccurrence occurrence, string file) =>
            string.Equals(occurrence.Path, Path.Combine(output, file), StringComparison.OrdinalIgnoreCase);
        const int maxRows = 32;
        var nativeNames = new List<(string Mate, string? FullName)>();
        IReadOnlySet<string>? localNames = null;
        string? dimensionError = null;
        try
        {
            localNames = AssemblyEquationPreservation.ReadNewMateDimensions(model, after, created.Mates, (mate, name) =>
            {
                if (nativeNames.Count < maxRows)
                    nativeNames.Add((mate, name));
            }, cancel);
        }
        catch (Exception error) when (error is IOException or COMException)
        {
            dimensionError = error.Message;
        }

        report(new("assemblyEquationFixture", path, JsonSerializer.Serialize(new
        {
            before = Snapshot(before),
            after = Snapshot(after),
            createdMates = created.Mates.Take(maxRows).Select(mate => new { mate.Identity, mate.Name, mate.Type, mate.Dimensions }),
            nativeNames = nativeNames.Select(item => new { item.Mate, item.FullName }),
            localNames = localNames?.Order(StringComparer.Ordinal).Take(maxRows).ToArray(),
            dimensionError,
        }, Wire)));

        static object Snapshot(AgentAssemblySnapshot snapshot) => new
        {
            settings = snapshot.EquationSettings,
            rowCount = snapshot.Equations.Length,
            rows = snapshot.Equations.Take(maxRows).Select(row => row with { Text = AssemblyEquationPreservation.EvidenceText(row.Text) }),
        };
    }

    internal static bool MatchesAssemblyEquationEvidenceFixture(string? instanceName, string root, string? optIn) =>
        instanceName is { Length: 12 } && instanceName == optIn &&
        instanceName.StartsWith("u2a-", StringComparison.Ordinal) && instanceName[4..].All(char.IsAsciiHexDigitLower) &&
        string.Equals(root, Path.Combine(@"C:\SwAgentSpikes", instanceName, "p", "AppData", "Local", "SwAgentData-" + instanceName),
            StringComparison.OrdinalIgnoreCase);
}
#endif
