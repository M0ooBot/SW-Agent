#if DEBUG
using System.Diagnostics;
using System.IO.Pipes;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Host.Tests;

public sealed class WorkerHandshakeTests
{
    [Fact]
    public async Task User_worker_advertises_both_equation_curve_routes_in_ready()
    {
        var pipeName = Endpoints.NewWorkerPipeName();
        var instance = Guid.NewGuid().ToString("N");
        var dataRoot = DataRoot.ForCurrentUser(instance);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SwAgent.Host.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // The empty allow list keeps this worker isolated from all running SolidWorks processes.
        var selection = new SelectionMessage([], AllowedOnly: []).ToCommandLine();
        foreach (var argument in new[] { "--pipe", pipeName, "--slot", "user", "--instance", instance, "--selection", selection })
            start.ArgumentList.Add(argument);

        using var worker = Process.Start(start) ?? throw new InvalidOperationException("Could not start the worker.");
        try
        {
            await pipe.WaitForConnectionAsync(deadline.Token);
            await using var channel = new FramedChannel(pipe, leaveOpen: true);
            var ready = Assert.IsType<ReadyMessage>(await channel.ReceiveAsync(deadline.Token));
            await channel.SendAsync(new ShutdownMessage(), deadline.Token);
            await worker.WaitForExitAsync(deadline.Token);

            Assert.Equal(0, worker.ExitCode);
            Assert.Equal(ConnectionState.NoSolidWorks, ready.State);
            Assert.NotNull(ready.WriteCapabilities);
            Assert.Contains(AgentWritePlan.FirstSaveSetEquationCurves, ready.WriteCapabilities);
            Assert.Contains(AgentWritePlan.LiveAssemblyEditEquationCurves, ready.WriteCapabilities);
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill(entireProcessTree: true);
                worker.WaitForExit();
            }

            if (Directory.Exists(dataRoot.Root))
                Directory.Delete(dataRoot.Root, recursive: true);
        }
    }
}
#endif
