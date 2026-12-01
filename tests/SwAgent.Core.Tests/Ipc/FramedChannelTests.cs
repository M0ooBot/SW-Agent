using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

/// <summary>Frames: 4-byte little-endian length, UTF-8 JSON, 64 MiB limit (SPEC/01 §5.1).</summary>
public sealed class FramedChannelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Frames_carry_messages_in_order()
    {
        using var buffer = new MemoryStream();
        await using (var writer = new FramedChannel(buffer, leaveOpen: true))
        {
            await writer.SendAsync(new ReadyMessage("0.1.0", ConnectionState.Attached), Ct);
            await writer.SendAsync(new CancelMessage(JobId.New()), Ct);
            await writer.SendAsync(new ShutdownMessage(), Ct);
        }

        buffer.Position = 0;
        await using var reader = new FramedChannel(buffer, leaveOpen: true);
        Assert.IsType<ReadyMessage>(await reader.ReceiveAsync(Ct));
        Assert.IsType<CancelMessage>(await reader.ReceiveAsync(Ct));
        Assert.IsType<ShutdownMessage>(await reader.ReceiveAsync(Ct));
        Assert.Null(await reader.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Frame_is_a_little_endian_length_then_json()
    {
        using var buffer = new MemoryStream();
        await using (var writer = new FramedChannel(buffer, leaveOpen: true))
            await writer.SendAsync(new ShutdownMessage(), Ct);

        var bytes = buffer.ToArray();
        var json = """{"type":"shutdown"}"""u8.ToArray();
        Assert.Equal(json.Length, BinaryPrimitives.ReadInt32LittleEndian(bytes));
        Assert.Equal(json, bytes[4..]);
    }

    // Issue #18: a negotiated write echoes its code in the preflight plan and carries it again in the approved act. The longest
    // code, in a character that escapes to six bytes, still travels in one worker frame, both ways.
    [Fact]
    public async Task A_write_plan_with_the_longest_worst_escaping_code_fits_a_frame()
    {
        var code = new string((char)1, VerifiedScriptRequest.MaxCodeLength);
        var request = new AgentWriteRequest(new InstanceRef(42, DateTimeOffset.UnixEpoch.AddDays(1)), code, "edits-open-document", [], null,
            new JsonObject(), "part", null, "agent-managed", new string('<', 4096), "generation");
        var plan = new AgentWritePlan(request, AgentWritePlan.CreatePart, "34.1.1", false, "retain-artifacts", null, null, null,
            new JsonObject { ["evidence"] = new string('"', 65_536) });
        var preflight = ResultMessage.Success(JobId.New(), JsonSerializer.SerializeToElement(
            new JsonObject { [AgentWriteActRequest.ApprovalField] = plan.ToJson() }), new JobTiming(0, 1, 1, 2));
        var act = new AgentWriteActRequest("c_" + new string('0', 26), "session", Guid.NewGuid().ToString("N"), plan.ComputeHash(), plan);
        var run = new RunMessage(JobId.New(), JobKind.Tool, act.ToPayload(), CallerInfo.Windows, new JobDeadlines(60_000, 600_000),
            AgentWriteActRequest.Tool);

        using var buffer = new MemoryStream();
        await using (var writer = new FramedChannel(buffer, leaveOpen: true))
        {
            await writer.SendAsync(preflight, Ct);
            await writer.SendAsync(run, Ct);
        }
        Assert.InRange(buffer.Length, 2L * 6 * VerifiedScriptRequest.MaxCodeLength, FramedChannel.MaxFrameBytes / 16);

        buffer.Position = 0;
        await using var reader = new FramedChannel(buffer, leaveOpen: true);
        var received = Assert.IsType<ResultMessage>(await reader.ReceiveAsync(Ct));
        var echoed = JsonNode.Parse(received.Value!.Value.GetRawText())![AgentWriteActRequest.ApprovalField]!;
        Assert.Equal(code, AgentWritePlan.Parse(echoed).Request.Code);
        var dispatched = Assert.IsType<RunMessage>(await reader.ReceiveAsync(Ct));
        Assert.Equal(code, AgentWriteActRequest.Parse(dispatched.Payload).Plan.Request.Code);
    }

    [Fact]
    public async Task Oversized_message_is_refused_before_anything_is_written()
    {
        using var buffer = new MemoryStream();
        await using var channel = new FramedChannel(buffer, leaveOpen: true, maxFrameBytes: 16);
        await Assert.ThrowsAsync<IpcProtocolException>(() => channel.SendAsync(new ReadyMessage("0.1.0", ConnectionState.Attached), Ct));
        Assert.Equal(0, buffer.Length);
    }

    [Fact]
    public async Task Message_at_the_limit_passes()
    {
        var size = IpcSerializerSize(new ShutdownMessage());
        using var buffer = new MemoryStream();
        await using var channel = new FramedChannel(buffer, leaveOpen: true, maxFrameBytes: size);
        await channel.SendAsync(new ShutdownMessage(), Ct);
        buffer.Position = 0;
        Assert.IsType<ShutdownMessage>(await channel.ReceiveAsync(Ct));
    }

    [Theory]
    [InlineData((uint)FramedChannel.MaxFrameBytes + 1)]
    [InlineData(uint.MaxValue)]
    public async Task Header_over_64_MiB_is_a_protocol_error_without_reading_on(uint length)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, length);
        using var stream = new MemoryStream(header);
        await using var channel = new FramedChannel(stream);
        var ex = await Assert.ThrowsAsync<IpcProtocolException>(() => channel.ReceiveAsync(Ct));
        Assert.Contains("frame limit", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Header_of_exactly_64_MiB_is_accepted_and_then_read()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, FramedChannel.MaxFrameBytes);
        using var stream = new MemoryStream(header);
        await using var channel = new FramedChannel(stream);
        var ex = await Assert.ThrowsAsync<IpcProtocolException>(() => channel.ReceiveAsync(Ct));
        Assert.Contains("ended inside", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Smaller_limit_applies_to_reads()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 17);
        using var stream = new MemoryStream(header);
        await using var channel = new FramedChannel(stream, maxFrameBytes: 16);
        await Assert.ThrowsAsync<IpcProtocolException>(() => channel.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Empty_frame_is_a_protocol_error()
    {
        using var stream = new MemoryStream(new byte[4]);
        await using var channel = new FramedChannel(stream);
        await Assert.ThrowsAsync<IpcProtocolException>(() => channel.ReceiveAsync(Ct));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Stream_ending_inside_a_header_is_a_protocol_error(int bytes)
    {
        using var stream = new MemoryStream(new byte[bytes]);
        await using var channel = new FramedChannel(stream);
        await Assert.ThrowsAsync<IpcProtocolException>(() => channel.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Stream_ending_inside_a_payload_is_a_protocol_error()
    {
        var frame = new byte[4 + 5];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, 10);
        using var stream = new MemoryStream(frame);
        await using var channel = new FramedChannel(stream);
        await Assert.ThrowsAsync<IpcProtocolException>(() => channel.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Garbage_payload_is_a_protocol_error()
    {
        var json = "not json"u8.ToArray();
        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)json.Length);
        json.CopyTo(frame, 4);
        using var stream = new MemoryStream(frame);
        await using var channel = new FramedChannel(stream);
        await Assert.ThrowsAsync<IpcProtocolException>(() => channel.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Concurrent_sends_over_a_named_pipe_never_interleave()
    {
        var name = Endpoints.NewWorkerPipeName();
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await Task.WhenAll(server.WaitForConnectionAsync(Ct), client.ConnectAsync(Ct));

        await using var sender = new FramedChannel(client, leaveOpen: true);
        await using var receiver = new FramedChannel(server, leaveOpen: true);

        const int Senders = 8;
        const int PerSender = 50;
        var big = new string('x', 100_000);
        var sends = Enumerable.Range(0, Senders).Select(s => Task.Run(async () =>
        {
            for (var i = 0; i < PerSender; i++)
                await sender.SendAsync(new ReadyMessage($"{s}:{i}:{big}", ConnectionState.Attached), Ct);
        }, Ct)).ToArray();

        var seen = new Dictionary<int, int>();
        for (var n = 0; n < Senders * PerSender; n++)
        {
            var ready = Assert.IsType<ReadyMessage>(await receiver.ReceiveAsync(Ct));
            var parts = ready.KitVersion.Split(':');
            Assert.Equal(big, parts[2]);
            var s = int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
            var i = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(seen.GetValueOrDefault(s), i); // each sender's frames arrive whole and in order
            seen[s] = i + 1;
        }
        await Task.WhenAll(sends);
    }

    [Fact]
    public async Task Frame_is_written_in_one_call()
    {
        using var inner = new MemoryStream();
        await using var counting = new CountingStream(inner);
        await using var channel = new FramedChannel(counting, leaveOpen: true);
        await channel.SendAsync(new ReadyMessage("0.1.0", ConnectionState.Attached), Ct);
        Assert.Equal(1, counting.Writes);
    }

    [Fact]
    public async Task Cancelled_receive_inside_a_frame_faults_the_channel()
    {
        var name = Endpoints.NewWorkerPipeName();
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await Task.WhenAll(server.WaitForConnectionAsync(Ct), client.ConnectAsync(Ct));

        // A header announcing 100 bytes, then only 10 of them: the receive waits inside the frame.
        var partial = new byte[4 + 10];
        BinaryPrimitives.WriteUInt32LittleEndian(partial, 100);
        // Pipes have no buffer here: the write completes as the receiver reads it, so it is not awaited first.
        var write = client.WriteAsync(partial, Ct).AsTask();

        await using var receiver = new FramedChannel(server, leaveOpen: true);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receiver.ReceiveAsync(cancel.Token));
        await write;

        Assert.True(receiver.IsFaulted);
        await Assert.ThrowsAsync<IpcChannelFaultedException>(() => receiver.ReceiveAsync(Ct));
        await Assert.ThrowsAsync<IpcChannelFaultedException>(() => receiver.SendAsync(new ShutdownMessage(), Ct));
    }

    [Fact]
    public async Task Protocol_error_faults_the_channel()
    {
        using var stream = new MemoryStream(new byte[4]);
        await using var channel = new FramedChannel(stream);
        await Assert.ThrowsAsync<IpcProtocolException>(() => channel.ReceiveAsync(Ct));
        await Assert.ThrowsAsync<IpcChannelFaultedException>(() => channel.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Send_cancelled_while_waiting_for_its_turn_writes_nothing_and_leaves_the_channel_usable()
    {
        using var inner = new MemoryStream();
        await using var gate = new GatedStream(inner);
        await using var channel = new FramedChannel(gate, leaveOpen: true);

        var first = channel.SendAsync(new ReadyMessage("first", ConnectionState.Attached), Ct); // holds the lock inside Write
        await gate.Entered.WaitAsync(Ct);

        using var cancel = new CancellationTokenSource();
        var second = channel.SendAsync(new ReadyMessage("second", ConnectionState.Attached), cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        gate.Release.Release();
        await first;
        Assert.False(channel.IsFaulted);
        await channel.SendAsync(new ShutdownMessage(), Ct);

        inner.Position = 0;
        await using var reader = new FramedChannel(inner, leaveOpen: true);
        Assert.Equal("first", Assert.IsType<ReadyMessage>(await reader.ReceiveAsync(Ct)).KitVersion);
        Assert.IsType<ShutdownMessage>(await reader.ReceiveAsync(Ct));
        Assert.Null(await reader.ReceiveAsync(Ct));
    }

    [Fact]
    public async Task Disposing_during_a_send_lets_it_finish_and_refuses_later_calls()
    {
        using var inner = new MemoryStream();
        await using var gate = new GatedStream(inner);
        var channel = new FramedChannel(gate, leaveOpen: true);
        var send = channel.SendAsync(new ReadyMessage("first", ConnectionState.Attached), Ct);
        await gate.Entered.WaitAsync(Ct);

        await channel.DisposeAsync();           // while the send holds the lock inside its write
        gate.Release.Release();
        await send;                             // finishes, and releasing the lock does not throw
        await Assert.ThrowsAsync<ObjectDisposedException>(() => channel.SendAsync(new ShutdownMessage(), Ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => channel.ReceiveAsync(Ct));
        await channel.DisposeAsync();           // twice is fine
    }

    [Fact]
    public async Task Object_disposed_from_the_stream_faults_the_channel()
    {
        var inner = new MemoryStream();
        await using var channel = new FramedChannel(inner, leaveOpen: true);
        await inner.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => channel.SendAsync(new ShutdownMessage(), Ct));
        Assert.True(channel.IsFaulted);
        await Assert.ThrowsAsync<IpcChannelFaultedException>(() => channel.SendAsync(new ShutdownMessage(), Ct));
    }

    private static int IpcSerializerSize(IpcMessage message) => IpcSerializer.Serialize(message).Length;

    private sealed class CountingStream(Stream inner) : DelegatingStream(inner)
    {
        public int Writes { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    /// <summary>Blocks the first write until released, so a second send has to wait for the lock.</summary>
    private sealed class GatedStream(Stream inner) : DelegatingStream(inner)
    {
        private int _writes;

        public SemaphoreSlim Entered { get; } = new(0);

        public SemaphoreSlim Release { get; } = new(0);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _writes) == 1)
            {
                Entered.Release();
                await Release.WaitAsync(CancellationToken.None);
            }
            await base.WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Entered.Dispose();
                Release.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private abstract class DelegatingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);
    }
}
