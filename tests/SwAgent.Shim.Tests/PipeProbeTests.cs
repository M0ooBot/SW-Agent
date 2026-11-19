using System.IO.Pipes;
using Xunit;

namespace SwAgent.Shim.Tests;

/// <summary>Absent against busy through WaitNamedPipe's outcome (SPEC/02 §10.3).</summary>
public sealed class PipeProbeTests
{
    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(false, 121, true)] // ERROR_SEM_TIMEOUT: every instance busy
    [InlineData(false, 2, false)] // ERROR_FILE_NOT_FOUND
    public void WaitNamedPipe_outcomes(bool succeeded, int error, bool present) =>
        Assert.Equal(present ? PipeState.Present : PipeState.Absent, NamedPipeProbe.Classify(succeeded, error));

    [Fact]
    public void A_pipe_nobody_serves_is_absent() =>
        Assert.Equal(PipeState.Absent, new NamedPipeProbe("SwAgent-test-nobody-" + Guid.NewGuid().ToString("N")).Check());

    [Fact]
    public async Task A_pipe_with_every_instance_busy_is_present_and_the_probe_never_connects()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = "SwAgent-test-busy-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Assert.Equal(PipeState.Present, new NamedPipeProbe(name).Check());
        Assert.False(server.IsConnected); // the probe took no instance

        var accepting = server.WaitForConnectionAsync(ct);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        await client.ConnectAsync(5000, ct);
        await accepting;
        Assert.Equal(PipeState.Present, new NamedPipeProbe(name).Check()); // its one instance is taken
    }
}
