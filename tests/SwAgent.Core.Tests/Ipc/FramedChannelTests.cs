using System.Buffers.Binary;
using System.IO.Pipes;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;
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

    private static int IpcSerializerSize(IpcMessage message) => IpcSerializer.Serialize(message).Length;
}
