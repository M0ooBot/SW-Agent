#if DEBUG
using SolidWorks.Interop.swconst;
using SwAgent.Core.Paths;

namespace SwAgent.Host.Jobs;

internal static class U2GearMateEvidence
{
    internal const string ObservedRevision = "32.5.0";
    internal const string ObservedInstance = "e3populatedasmd64ff9de0eba4d";
    internal const string JournalSha256 = "17C44DA76FC80AA1B71385F5B2012F564BCBE9A9F5FAF41F255C65A32096D821";
    internal const double RequestedNumerator = 20;
    internal const double RequestedDenominator = 60;
    internal const bool RequestedFlip = false;
    internal const double ObservedNumerator = 60;
    internal const double ObservedDenominator = 20;
    // The source document scopes this token. The exact P and W seeds each expose their own Gear Axis with this ID.
    internal const string ObservedAxis = "component-entity:aEIAAAEAAAD//v8AAAAAABoAAAA=";

    internal static bool MatchesObservedRatio(string revision, double numerator, double denominator, bool reverse) =>
        !reverse && (revision == ObservedRevision
            ? numerator == ObservedNumerator && denominator == ObservedDenominator
            : numerator == RequestedNumerator && denominator == RequestedDenominator);

    internal static bool MatchesObservedEndpoints(AgentAssemblySnapshot state, AssemblyMate mate,
        IReadOnlyCollection<string> childPaths, int firstDirection, int secondDirection) =>
        state.Configuration == "Default" && mate.Alignment == (int)swMateAlign_e.swMateAlignCLOSEST &&
        mate.Endpoints.Length == 2 && firstDirection == 1 && secondDirection == 1 &&
        Matches(mate.Endpoints[0], "P.sldprt", state, childPaths) &&
        Matches(mate.Endpoints[1], "W.sldprt", state, childPaths);

    private static bool Matches(AssemblyMateEndpoint endpoint, string leaf,
        AgentAssemblySnapshot state, IReadOnlyCollection<string> childPaths)
    {
        var expected = childPaths.SingleOrDefault(path => PathIdentity.Comparer.Equals(Path.GetFileName(path), leaf));
        return expected is not null && endpoint.Type == (int)swSelectType_e.swSelDATUMAXES &&
            endpoint.PortableEntity == ObservedAxis && endpoint.Entity.Length != 0 &&
            state.Components.Any(owner => owner.Name == endpoint.Component && owner.Identity.Length != 0 &&
                PathIdentity.Comparer.Equals(owner.Path, expected) && owner.Configuration == "Default");
    }
}
#endif
