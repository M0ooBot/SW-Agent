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
        await File.WriteAllBytesAsync(worker, "MZ"u8.ToArray(), cancel);
        await Assert.ThrowsAsync<Win32Exception>(() => UpdateWorkerHealth.VerifyRuntimeAsync(worker, cancel));
    }
}
