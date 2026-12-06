#if DEBUG
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;

namespace SwAgent.Host.Jobs;

internal static class U2GearMateEvidence
{
    internal const double RequestedNumerator = 20;
    internal const double RequestedDenominator = 60;
    internal const bool RequestedFlip = false;
    internal const string Sp5Axis = "component-entity:aEIAAAEAAAD//v8AAAAAABoAAAA=";
    internal const string Sp0Axis = "component-entity:OEoAAAEAAAD//v8AAAAAABoAAAA=";

    internal sealed record Observation(string Instance, string JournalSha256, string Configuration, string Axis,
        double Numerator, double Denominator, bool Reverse);

    // The portable axis token is scoped by its exact source document. Each revision's
    // two pinned seeds exposed the same token for their respective Gear Axis.
    internal static Observation? ForRevision(string revision) => revision switch
    {
        StepRevisionQualification.SolidWorks2024Sp5 => new("e3populatedasmd64ff9de0eba4d",
            "17C44DA76FC80AA1B71385F5B2012F564BCBE9A9F5FAF41F255C65A32096D821", "Default", Sp5Axis, 60, 20, false),
        StepRevisionQualification.SolidWorks2026Sp0 => new("e3populatedasmf1506647a8464b",
            "0144F5CAC528EDFCEB88F03E5302D79B0B4B29015369DBC993CDB95B984A4713", "Default", Sp0Axis, 60, 20, false),
        _ => null,
    };

    internal static bool MatchesObservedRatio(Observation? observation, double numerator, double denominator, bool reverse) =>
        numerator == (observation?.Numerator ?? RequestedNumerator) &&
        denominator == (observation?.Denominator ?? RequestedDenominator) &&
        reverse == (observation?.Reverse ?? RequestedFlip);

    internal static bool MatchesObservedEndpoints(Observation observation, AgentAssemblySnapshot state, AssemblyMate mate,
        IReadOnlyCollection<string> childPaths, int firstDirection, int secondDirection) =>
        state.Configuration == observation.Configuration && mate.Alignment == (int)swMateAlign_e.swMateAlignCLOSEST &&
        mate.Endpoints.Length == 2 && firstDirection == 1 && secondDirection == 1 &&
        Matches(mate.Endpoints[0], "P.sldprt", observation, state, childPaths) &&
        Matches(mate.Endpoints[1], "W.sldprt", observation, state, childPaths);

    private static bool Matches(AssemblyMateEndpoint endpoint, string leaf, Observation observation,
        AgentAssemblySnapshot state, IReadOnlyCollection<string> childPaths)
    {
        var expected = childPaths.SingleOrDefault(path => PathIdentity.Comparer.Equals(Path.GetFileName(path), leaf));
        return expected is not null && endpoint.Type == (int)swSelectType_e.swSelDATUMAXES &&
            endpoint.PortableEntity == observation.Axis && endpoint.Entity.Length != 0 &&
            state.Components.Any(owner => owner.Name == endpoint.Component && owner.Identity.Length != 0 &&
                PathIdentity.Comparer.Equals(owner.Path, expected) && owner.Configuration == observation.Configuration);
    }
}
#endif
