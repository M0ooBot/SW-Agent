#if DEBUG
using System.Diagnostics;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AgentSaveSetAcceptanceTests
{
    [Fact]
    public void Simulated_native_call_does_not_return_early_when_stop_releases_input_and_cancels()
    {
        var duration = TimeSpan.FromMilliseconds(80);
        var elapsed = Stopwatch.StartNew();

        AgentSaveSetAcceptance.WaitForControl(simulatesNativeCall: true, () => false, duration,
            new CancellationToken(true));

        Assert.True(elapsed.Elapsed >= duration / 2);
    }

    [Fact]
    public void Cooperative_pause_observes_cancellation()
    {
        Assert.Throws<OperationCanceledException>(() =>
            AgentSaveSetAcceptance.WaitForControl(simulatesNativeCall: false, () => true, TimeSpan.FromSeconds(1),
                new CancellationToken(true)));
    }

    [Fact]
    public void Published_arm_is_readable_during_the_worker_pause_and_does_not_allow_writes()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var marker = Path.Combine(directory.FullName, "approved-change.json");
            var entered = Path.ChangeExtension(marker, ".entered");
            const string payload = """{"mode":"beforeSaveAs","mutation":"pause-release","documentRef":"document:approved"}""";
            File.WriteAllText(marker, payload);

            using var worker = AgentSaveSetAcceptance.OpenMarker(marker);
            File.Move(marker, entered);
            Assert.False(File.Exists(marker));
            using (var tray = File.OpenRead(entered))
            using (var reader = new StreamReader(tray))
                Assert.Equal(payload, reader.ReadToEnd());

            Assert.Throws<IOException>(() =>
            {
                using var writer = File.Open(entered, FileMode.Open, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
            });
        }
        finally { directory.Delete(recursive: true); }
    }
}
#endif
