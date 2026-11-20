using SwAgent.Host.Documents;
using Xunit;

namespace SwAgent.Host.Tests.Documents;

public sealed class UiOwnershipTests
{
    [Fact]
    public void NoPriorActiveWindowKeepsOnlyAProvenWindowShownForTheUser()
    {
        var shown = new UiDocument("", "shown", Guid.NewGuid());

        Assert.Equal(UiDisposition.KeepShownWindow,
            UiOwnership.DecideActivation(null, shown, shown, UiEvidence.UninterruptedWorkerAction, shownForUser: true));
        Assert.Equal(UiDisposition.Ambiguous,
            UiOwnership.DecideActivation(null, shown, shown, UiEvidence.Unattributed, shownForUser: true));
    }

    [Fact]
    public void MatchingWorkerStateWithUnattributedMutationDoesNotAllowRestore() =>
        Assert.Equal(UiDisposition.Ambiguous, UiOwnership.Decide(false, true, UiEvidence.Unattributed));

    [Fact]
    public void LaterGenericChangeInvalidatesAnInteractiveSignal()
    {
        var checkpoint = new PartUiObservation.Sample(0, 0, 0, 0, 0);
        var handAction = new PartUiObservation.Sample(1, 3, 4, 2, 1);
        var laterRawChange = new PartUiObservation.Sample(1, 5, 4, 3, 1);

        Assert.True(handAction.ShowsInteractivePickAfter(checkpoint));
        Assert.True(handAction.ShowsActiveTakeoverAfter(checkpoint));
        Assert.False(laterRawChange.ShowsInteractivePickAfter(checkpoint));
        Assert.False(laterRawChange.ShowsActiveTakeoverAfter(checkpoint));
    }
}
