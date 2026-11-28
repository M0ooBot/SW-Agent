using System.ComponentModel;
using SwAgent.Bridge.Updates;
using Xunit;

namespace SwAgent.Bridge.Tests.Updates;

public sealed class UpdateWorkerHealthTests
{
    [Fact]
    public async Task Missing_cad_does_not_allow_a_missing_or_truncated_worker_to_pass_the_runtime_probe()
    {
        using var folder = new TempFolder();
        var worker = Path.Combine(folder.Path, "SwAgent.Host.exe");
        var cancel = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<FileNotFoundException>(() => UpdateWorkerHealth.VerifyRuntimeAsync(worker, cancel));
        // An empty image fails CreateProcess quietly. A bare "MZ" stub is classified as a 16-bit
        // program and makes Windows show an "Unsupported 16-Bit Application" dialog.
        await File.WriteAllBytesAsync(worker, [], cancel);
        await Assert.ThrowsAsync<Win32Exception>(() => UpdateWorkerHealth.VerifyRuntimeAsync(worker, cancel));
    }
}
