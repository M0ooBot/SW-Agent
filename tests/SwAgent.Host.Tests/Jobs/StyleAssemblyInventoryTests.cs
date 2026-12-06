#if DEBUG
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class StyleAssemblyInventoryTests
{
    private static readonly UiDocument Assembly = new(@"C:\Private\Style.sldasm", "Style", Guid.NewGuid());
    private static readonly UiDocument Part = new(@"C:\Private\Support.sldprt", "Support.sldprt", Guid.NewGuid());

    [Fact]
    public void OpenFailureStillRestoresThePrivateOpenPreference()
    {
        var fault = new IOException("Native open failed.");
        bool restored = false;
        var actual = Assert.Throws<IOException>(() => AgentAcceptanceFixture.WithStylePresentationRestore<int>(
            () => throw fault, () => restored = true, _ => throw new InvalidOperationException("Unexpected restore failure.")));
        Assert.Same(fault, actual);
        Assert.True(restored);
    }

    [Fact]
    public void LostRestorationAuthorityPreservesPrimaryFailureAndRecordsRecoveryEvidence()
    {
        var open = new IOException("Native open failed.");
        var restore = new IOException("The original private frame is no longer trusted.");
        Exception? recorded = null;
        bool changedPreference = false;
        bool samePrivateFrame = false;
        void Restore()
        {
            if (!samePrivateFrame)
                throw restore;
            changedPreference = true;
        }

        var actual = Assert.Throws<IOException>(() => AgentAcceptanceFixture.WithStylePresentationRestore<int>(
            () => throw open, Restore, error => recorded = error));
        Assert.Same(open, actual);
        Assert.Same(restore, recorded);
        Assert.False(changedPreference);
        Assert.Equal(restore.Message, open.Data["StylePresentationRestoreError"]);
    }

    [Fact]
    public void RestoreFailureCannotReportSuccessfulPresentation()
    {
        var restore = new IOException("Original option could not be restored.");
        Exception? recorded = null;
        var actual = Assert.Throws<IOException>(() => AgentAcceptanceFixture.WithStylePresentationRestore(
            () => true, () => throw restore, error => recorded = error));
        Assert.Same(restore, actual);
        Assert.Same(restore, recorded);
    }

    [Fact]
    public void ShowingOnlyTheSameCleanAssemblyPreservesTheReopenedFamily()
    {
        AgentDocumentState parent = new("document:parent", Assembly.Path, Assembly.Title, "Default", false, 104, 2, false);
        AgentDocumentState child = new("document:child", Part.Path, Part.Title, "Default", false, 123, 1, false);
        var shown = parent with { Visible = true };
        Assert.True(AgentAcceptanceFixture.StylePresentationPreserved(parent, shown, child, child));
        Assert.False(AgentAcceptanceFixture.StylePresentationPreserved(parent, parent, child, child));
        Assert.False(AgentAcceptanceFixture.StylePresentationPreserved(parent, shown with { Dirty = true }, child, child));
        Assert.False(AgentAcceptanceFixture.StylePresentationPreserved(parent, shown with { DocumentRef = "document:replacement" },
            child, child));
        Assert.False(AgentAcceptanceFixture.StylePresentationPreserved(parent, shown, child, child with { Visible = true }));
    }

    [Fact]
    public void SameSlotsMatchRegardlessOfEnumerationOrder()
    {
        Assert.True(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Part, Assembly]));
    }

    [Fact]
    public void NativeSaveAllowsExtensionCasingOfTheExactActiveTarget()
    {
        var canonicalized = Part with { Path = @"C:\Private\Support.SLDPRT", Title = "Support.SLDPRT" };
        Assert.Equal(canonicalized, AgentAcceptanceFixture.StyleSaveTarget(Part, [Part, Assembly],
            canonicalized, [Assembly, canonicalized]));
        Assert.Equal(Part, AgentAcceptanceFixture.StyleSaveTarget(Part, [Part], Part, [Part]));
    }

    [Theory]
    [InlineData(@"C:\Private\support.SLDPRT", "support.SLDPRT")]
    [InlineData(@"C:\Other\Support.SLDPRT", "Support.SLDPRT")]
    [InlineData(@"C:\Private\Support.SLDASM", "Support.SLDASM")]
    [InlineData(@"C:\Private\Support.SLDPRT", "Unrelated.SLDPRT")]
    public void NativeSaveRejectsUnrelatedPathOrTitleDrift(string path, string title)
    {
        var changed = Part with { Path = path, Title = title };
        Assert.Null(AgentAcceptanceFixture.StyleSaveTarget(Part, [Part], changed, [changed]));
    }

    [Fact]
    public void NativeSaveRejectsReplacementAndSiblingCasingChanges()
    {
        var replacement = Part with { Identity = Guid.NewGuid(), Path = @"C:\Private\Support.SLDPRT", Title = "Support.SLDPRT" };
        Assert.Null(AgentAcceptanceFixture.StyleSaveTarget(Part, [Part], replacement, [replacement]));

        var saved = replacement with { Identity = Part.Identity };
        var sibling = Assembly with { Path = @"C:\Private\Style.SLDASM" };
        Assert.Null(AgentAcceptanceFixture.StyleSaveTarget(Part, [Part, Assembly], saved, [saved, sibling]));
        Assert.Null(AgentAcceptanceFixture.StyleSaveTarget(Part, [Part], saved, [saved, sibling]));
    }

    [Fact]
    public void SameComIdentityDoesNotPermitASiblingToChangePath()
    {
        var changed = Part with { Path = @"C:\Other\Support.sldprt" };
        Assert.False(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Assembly, changed]));
    }

    [Fact]
    public void SameComIdentityAndPathDoNotPermitASiblingToChangeTitle()
    {
        var changed = Part with { Title = "Different Support" };
        Assert.False(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Assembly, changed]));
    }

    [Fact]
    public void ReopeningTheSameSiblingPathDoesNotPreserveTheSlot()
    {
        var changed = Part with { Identity = Guid.NewGuid() };
        Assert.False(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Assembly, changed]));
    }

    [Fact]
    public void AnAdditionalSlotPreventsExactOwnership()
    {
        var changed = Part with { Path = @"C:\Other\Support.sldprt", Identity = Guid.NewGuid() };
        Assert.False(AgentAcceptanceFixture.StyleInventoryMatches(Assembly, [Assembly, Part], Assembly, [Assembly, Part, changed]));
    }
}
#endif
