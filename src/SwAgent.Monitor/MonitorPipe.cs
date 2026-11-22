using System.IO.Pipes;
using System.Text.Json;
using SwAgent.Core.Ipc;

namespace SwAgent.Monitor;

internal static class MonitorPipe
{
    public static async Task WatchAsync(string name, MonitorView view, CancellationToken cancellationToken)
    {
        var reconnect = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(900, cancellationToken).ConfigureAwait(false);
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    handshake.CancelAfter(TimeSpan.FromSeconds(3));
                    var hello = new AgentHello(ClientRole.Monitor, HelloLine.ProtocolVersion, "SwAgent.Monitor", Guid.NewGuid().ToString("N"));
                    await HelloLine.WriteAsync(pipe, hello, handshake.Token).ConfigureAwait(false);
                    var reply = await HelloLine.ReadReplyAsync(pipe, handshake.Token).ConfigureAwait(false);
                    if (!reply.Ok)
                        throw new InvalidDataException(reply.Reason);
                }

                using var reader = new StreamReader(pipe);
                var needsSnapshot = true;
                while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    var message = JsonSerializer.Deserialize(line, MonitorJsonContext.Default.MonitorEnvelope);
                    if (message is not { Schema: 1 } || (needsSnapshot && message.Kind != "snapshot"))
                        throw new InvalidDataException("The bridge returned an unsupported monitor stream.");
                    if (!view.Apply(message, needsSnapshot && reconnect))
                        throw new InvalidDataException("The monitor missed an event. Reconnecting for a fresh snapshot.");
                    needsSnapshot = false;
                    reconnect = true;
                }
                view.Offline("Bridge disconnected. Reconnecting…");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                view.Offline("Bridge handshake timed out. Reconnecting…");
            }
            catch (TimeoutException)
            {
                view.Offline(reconnect ? "Bridge disconnected. Reconnecting…" : "Waiting for the bridge. Start SW-Agent to see activity.");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                view.Offline(error.Message);
            }
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
    }
}
