using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using Xunit;

namespace SwAgent.Host.Tests.Documents;

public sealed class HiddenOpenPresentationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_switch_during_cleanup_prevents_the_production_activation_restore(bool switchedBack)
    {
        var baseline = new UiDocument("baseline", "Baseline", Guid.NewGuid());
        var installed = new UiDocument("shown", "Shown", Guid.NewGuid());
        var user = new UiDocument("user", "User", Guid.NewGuid());
        var current = installed;
        long notices = 1;
        var findings = new List<JobFinding>();

        HiddenOpenPresentation.RestoreObservedActivation(baseline, installed, 0, () => notices, () => current,
            () =>
            {
                current = switchedBack ? installed : user;
                notices += switchedBack ? 2 : 1;
                return [baseline, installed, user];
            }, () => null, _ => throw new InvalidOperationException("The worker must not override the user's activation."), findings.Add);

        Assert.Equal("activationUncertain", Assert.Single(findings).Kind);
        Assert.Equal(switchedBack ? installed : user, current);
    }
}
