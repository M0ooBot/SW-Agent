using SwAgent.Win32.Files;
using Xunit;

namespace SwAgent.Win32.Tests.Files;

public sealed partial class FileWriteObservationTests
{
    /// <summary>
    /// Issue #64, third review: the live assembly edit proves SolidWorks holds a part's saved file against other writers with a deny-write
    /// open that must meet a sharing violation. That sharing violation breaks a handle-caching oplock on the file, which the act's
    /// observers hold on every open document, so the probe runs at preflight, before they are armed (ProtectedPartReload).
    /// </summary>
    [Fact]
    public void A_deny_write_probe_of_a_file_held_writable_meets_a_sharing_violation_and_breaks_the_observers_oplock()
    {
        var cancel = TestContext.Current.CancellationToken;
        var path = NewFile("held.txt");
        // How SolidWorks holds a part it loaded writable (spike 3): write access, sharing reads only.
        using var holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        using var observation = Arm(path);
        observation.CaptureBaseline(cancel);

        var probe = Assert.Throws<IOException>(() => { using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); });
        Assert.Equal(unchecked((int)0x80070020), probe.HResult);
        Assert.Contains(observation.Verify(cancel), finding => finding.Kind == FileObservationFindingKind.OplockBroken);
    }
}
