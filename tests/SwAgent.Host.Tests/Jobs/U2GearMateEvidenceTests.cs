#if DEBUG
using SolidWorks.Interop.swconst;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class U2GearMateEvidenceTests
{
    [Theory]
    [InlineData("32.5.0", 60, 20, false, true)]
    [InlineData("32.5.0", 20, 60, false, false)]
    [InlineData("32.5.0", 3, 1, false, false)]
    [InlineData("32.5.0", 60, 20, true, false)]
    [InlineData("34.0.0", 60, 20, false, true)]
    [InlineData("34.0.0", 20, 60, false, false)]
    [InlineData("34.0.0", 60, 20, true, false)]
    [InlineData("34.0.1", 60, 20, false, false)]
    [InlineData("34.0.1", 20, 60, false, true)]
    [InlineData("32.0.0", 60, 20, false, false)]
    [InlineData("32.0.0", 20, 60, false, true)]
    public void The_stored_tuple_is_exact_and_revision_specific(string revision, double numerator,
        double denominator, bool reverse, bool accepted) =>
        Assert.Equal(accepted, U2GearMateEvidence.MatchesObservedRatio(U2GearMateEvidence.ForRevision(revision),
            numerator, denominator, reverse));

    [Theory]
    [InlineData("32.5.0", false, "Default", "Default", 1, 1, U2GearMateEvidence.Sp5Axis, true)]
    [InlineData("32.5.0", true, "Default", "Default", 1, 1, U2GearMateEvidence.Sp5Axis, false)]
    [InlineData("32.5.0", false, "Alternate", "Default", 1, 1, U2GearMateEvidence.Sp5Axis, false)]
    [InlineData("32.5.0", false, "Default", "Alternate", 1, 1, U2GearMateEvidence.Sp5Axis, false)]
    [InlineData("32.5.0", false, "Default", "Default", 1, -1, U2GearMateEvidence.Sp5Axis, false)]
    [InlineData("32.5.0", false, "Default", "Default", -1, -1, U2GearMateEvidence.Sp5Axis, false)]
    [InlineData("32.5.0", false, "Default", "Default", 1, 0, U2GearMateEvidence.Sp5Axis, false)]
    [InlineData("32.5.0", false, "Default", "Default", 1, 1, U2GearMateEvidence.Sp0Axis, false)]
    [InlineData("34.0.0", false, "Default", "Default", 1, 1, U2GearMateEvidence.Sp0Axis, true)]
    [InlineData("34.0.0", true, "Default", "Default", 1, 1, U2GearMateEvidence.Sp0Axis, false)]
    [InlineData("34.0.0", false, "Default", "Alternate", 1, 1, U2GearMateEvidence.Sp0Axis, false)]
    [InlineData("34.0.0", false, "Default", "Default", -1, 1, U2GearMateEvidence.Sp0Axis, false)]
    [InlineData("34.0.0", false, "Default", "Default", 1, 1, U2GearMateEvidence.Sp5Axis, false)]
    public void Exact_ordered_axes_and_default_configurations_are_required(string revision, bool swap, string assemblyConfiguration,
        string wheelConfiguration, int pinionDirection, int wheelDirection, string wheelAxis, bool accepted)
    {
        const string pinionPath = @"C:\fixtures\P.sldprt";
        const string wheelPath = @"C:\fixtures\W.sldprt";
        var pinion = new AssemblyOccurrence("p", "Pinion-1", pinionPath, "Default", 2, false, false, null, false);
        var wheel = new AssemblyOccurrence("w", "Wheel-1", wheelPath, wheelConfiguration, 2, false, false, null, false);
        var observation = Assert.IsType<U2GearMateEvidence.Observation>(U2GearMateEvidence.ForRevision(revision));
        var pinionEndpoint = new AssemblyMateEndpoint(pinion.Name, "pinion endpoint", (int)swSelectType_e.swSelDATUMAXES,
            observation.Axis);
        var wheelEndpoint = new AssemblyMateEndpoint(wheel.Name, "wheel endpoint", (int)swSelectType_e.swSelDATUMAXES, wheelAxis);
        var mate = new AssemblyMate("gear", "GearMate1", "MateGearDim", false, 0, false, [],
            swap ? [wheelEndpoint, pinionEndpoint] : [pinionEndpoint, wheelEndpoint],
            Alignment: (int)swMateAlign_e.swMateAlignCLOSEST);
        var state = new AgentAssemblySnapshot(assemblyConfiguration, [pinion, wheel], [mate], []);

        Assert.Equal(accepted, U2GearMateEvidence.MatchesObservedEndpoints(observation, state, mate, [pinionPath, wheelPath],
            pinionDirection, wheelDirection));
    }
}
#endif
