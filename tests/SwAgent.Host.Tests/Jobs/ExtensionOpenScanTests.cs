using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/11 §4.1 on SolidWorks 2024: the worker's compiled code is scanned for calls that can open a document.</summary>
public sealed class ExtensionOpenScanTests
{
    [Fact]
    public void A_package_that_calls_an_open_member_is_named_and_one_that_does_not_is_not()
    {
        var host = Path.GetDirectoryName(typeof(ExtensionOpenScan).Assembly.Location)!;

        var found = ExtensionOpenScan.Find(host, [Path.GetFileName(typeof(ExtensionOpenScan).Assembly.Location)]);
        var clean = ExtensionOpenScan.Find(host, ["SwAgent.Win32.dll"]);

        Assert.Contains("OpenDoc6", found);
        Assert.DoesNotContain("ActiveDoc", found);
        Assert.Empty(clean);
    }

    [Theory]
    [InlineData("OpenDoc6", true)]
    [InlineData("IOpenDoc6", true)]
    [InlineData("NewDocument", true)]
    [InlineData("RunCommand", true)]
    [InlineData("ActiveDoc", false)]
    [InlineData("ActivateDoc3", false)]
    [InlineData("Activate", false)]
    [InlineData("GetOpenDocumentByName", false)]
    public void Only_members_that_can_open_count(string name, bool opens) => Assert.Equal(opens, UncheckedDocumentAccess.CanOpen(name));
}
