using System.Buffers.Binary;
using System.Collections.Immutable;
using SwAgent.Core.Errors;

namespace SwAgent.Host.Query.Server;

/// <summary>A compilation the worker asks the compile server for.</summary>
/// <param name="Code">The agent's code.</param>
/// <param name="Key">Its cache key (names the assembly).</param>
/// <param name="Limits">What the compilation may cost.</param>
/// <param name="Contract">Which source and reference contract to compile.</param>
/// <param name="TimeCalls">Whether a script's SolidWorks and Kit calls are to be timed.</param>
internal sealed record CompileRequest(string Code, string Key, QueryLimits Limits, CompileContract Contract = CompileContract.Query,
    bool TimeCalls = true);

/// <summary>What the compile server answers.</summary>
internal abstract record CompileResponse
{
    /// <summary>The time the server spent on the request.</summary>
    internal TimeSpan ServerElapsed { get; init; }

    /// <summary>The query compiled: the assembly and its portable PDB.</summary>
    internal sealed record Compiled(byte[] Image, byte[] Symbols, CallTimingMode Calls = CallTimingMode.Off) : CompileResponse;

    /// <summary>The query was refused (<c>compile_error</c>, <c>rejected_symbol</c>).</summary>
    internal sealed record Refused(QueryError Error) : CompileResponse;

    /// <summary>
    /// The server could not compile the query and ends after sending this; also made by the worker
    /// when it had to kill the server, or could not start one.
    /// </summary>
    /// <param name="Reason">What happened, for the agent.</param>
    /// <param name="Costly">Whether the query's cost was the cause (memory, time), rather than a failure of the compiler.</param>
    internal sealed record Exhausted(string Reason, bool Costly) : CompileResponse;
}

/// <summary>
/// The compile server's wire format, on two anonymous pipes of its own (never its standard input or
/// output, which nothing here reads or writes): frames of a 4-byte
/// little-endian length then the payload, written with <see cref="BinaryWriter"/> (UTF-8 strings).
/// One request, then its response, at a time.
/// </summary>
internal static class CompileProtocol
{
    /// <summary>The largest frame either side accepts.</summary>
    internal const int MaxFrameBytes = 64 * 1024 * 1024;

    private const byte RequestCompile = 1;
    private const byte RequestCompileScript = 2;
    private const byte ResponseCompiled = 1;
    private const byte ResponseRefused = 2;
    private const byte ResponseExhausted = 3;

    /// <summary>Writes a request frame.</summary>
    internal static void Write(Stream stream, CompileRequest request)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(request);
        WriteFrame(stream, writer =>
        {
            writer.Write(request.Contract == CompileContract.Script ? RequestCompileScript : RequestCompile);
            writer.Write(request.Code);
            writer.Write(request.Key);
            var l = request.Limits;
            writer.Write(l.MaxCodeLength);
            writer.Write(l.MaxBracketDepth);
            writer.Write(l.MaxNestedInterpolations);
            writer.Write(l.MaxNestingDepth);
            writer.Write(l.MaxLambdaNesting);
            writer.Write(l.MaxBindingCost);
            writer.Write(l.MaxStringConstantLength);
            writer.Write(l.MaxTypeSize);
            writer.Write(l.MaxImageBytes);
            writer.Write(l.CompileBudget.Ticks);
            writer.Write(l.ServerWallClockLimit.Ticks);
            writer.Write(l.ServerMemoryLimitBytes);
            writer.Write(request.TimeCalls);
        });
    }

    /// <summary>Reads a request frame; null when the input has ended.</summary>
    /// <exception cref="InvalidDataException">The frame is not a request.</exception>
    internal static CompileRequest? ReadRequest(Stream stream)
    {
        using var reader = ReadFrame(stream);
        if (reader is null)
            return null;
        var contract = reader.ReadByte() switch
        {
            RequestCompile => CompileContract.Query,
            RequestCompileScript => CompileContract.Script,
            _ => throw new InvalidDataException("Not a compile request."),
        };
        var code = reader.ReadString();
        var key = reader.ReadString();
        var limits = new QueryLimits
        {
            MaxCodeLength = reader.ReadInt32(),
            MaxBracketDepth = reader.ReadInt32(),
            MaxNestedInterpolations = reader.ReadInt32(),
            MaxNestingDepth = reader.ReadInt32(),
            MaxLambdaNesting = reader.ReadInt32(),
            MaxBindingCost = reader.ReadInt64(),
            MaxStringConstantLength = reader.ReadInt32(),
            MaxTypeSize = reader.ReadInt32(),
            MaxImageBytes = reader.ReadInt64(),
            CompileBudget = TimeSpan.FromTicks(reader.ReadInt64()),
            ServerWallClockLimit = TimeSpan.FromTicks(reader.ReadInt64()),
            ServerMemoryLimitBytes = reader.ReadInt64(),
        };
        return new CompileRequest(code, key, limits, contract, reader.ReadBoolean());
    }

    /// <summary>Writes a response frame.</summary>
    internal static void Write(Stream stream, CompileResponse response)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(response);
        WriteFrame(stream, writer =>
        {
            switch (response)
            {
                case CompileResponse.Compiled compiled:
                    writer.Write(ResponseCompiled);
                    WriteBytes(writer, compiled.Image);
                    WriteBytes(writer, compiled.Symbols);
                    writer.Write((byte)compiled.Calls);
                    break;
                case CompileResponse.Refused refused:
                    writer.Write(ResponseRefused);
                    writer.Write((int)refused.Error.Code);
                    writer.Write(refused.Error.Message);
                    writer.Write(refused.Error.Problems.Length);
                    foreach (var problem in refused.Error.Problems)
                    {
                        writer.Write(problem.Name);
                        writer.Write(problem.Description);
                        writer.Write(problem.Line ?? -1);
                        writer.Write(problem.Column ?? -1);
                    }
                    break;
                case CompileResponse.Exhausted exhausted:
                    writer.Write(ResponseExhausted);
                    writer.Write(exhausted.Reason);
                    writer.Write(exhausted.Costly);
                    break;
                default:
                    throw new ArgumentException("Unknown response.", nameof(response));
            }
            writer.Write(response.ServerElapsed.Ticks);
        });
    }

    /// <summary>Reads a response frame; null when the input has ended.</summary>
    /// <exception cref="InvalidDataException">The frame is not a response.</exception>
    internal static CompileResponse? ReadResponse(Stream stream)
    {
        using var reader = ReadFrame(stream);
        if (reader is null)
            return null;
        CompileResponse response = reader.ReadByte() switch
        {
            ResponseCompiled => new CompileResponse.Compiled(ReadBytes(reader), ReadBytes(reader), (CallTimingMode)reader.ReadByte()),
            ResponseRefused => new CompileResponse.Refused(ReadError(reader)),
            ResponseExhausted => new CompileResponse.Exhausted(reader.ReadString(), reader.ReadBoolean()),
            var kind => throw new InvalidDataException($"Unknown compile response kind {kind}."),
        };
        return response with { ServerElapsed = TimeSpan.FromTicks(reader.ReadInt64()) };
    }

    private static QueryError ReadError(BinaryReader reader)
    {
        var code = (ErrorCode)reader.ReadInt32();
        var message = reader.ReadString();
        var count = reader.ReadInt32();
        if (count is < 0 or > 100_000)
            throw new InvalidDataException("Bad problem count.");
        var problems = ImmutableArray.CreateBuilder<QueryProblem>(count);
        for (var i = 0; i < count; i++)
        {
            var name = reader.ReadString();
            var description = reader.ReadString();
            var line = reader.ReadInt32();
            var column = reader.ReadInt32();
            problems.Add(new QueryProblem(name, description, line < 0 ? null : line, column < 0 ? null : column));
        }
        return new QueryError(code, message, problems.MoveToImmutable());
    }

    private static void WriteBytes(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] ReadBytes(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length is < 0 or > MaxFrameBytes)
            throw new InvalidDataException("Bad byte count.");
        return reader.ReadBytes(length);
    }

    private static void WriteFrame(Stream stream, Action<BinaryWriter> write)
    {
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, System.Text.Encoding.UTF8, leaveOpen: true))
            write(writer);
        if (payload.Length > MaxFrameBytes)
            throw new InvalidDataException($"A compile-server frame of {payload.Length} bytes is over the {MaxFrameBytes}-byte limit.");
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, (int)payload.Length);
        stream.Write(header);
        stream.Write(payload.GetBuffer(), 0, (int)payload.Length);
        stream.Flush();
    }

    /// <summary>Reads one frame; null when the stream ends before it starts.</summary>
    private static BinaryReader? ReadFrame(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> header = stackalloc byte[4];
        var read = stream.ReadAtLeast(header, 4, throwOnEndOfStream: false);
        if (read == 0)
            return null;
        if (read < 4)
            throw new EndOfStreamException("The compile-server stream ended inside a frame header.");
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaxFrameBytes)
            throw new InvalidDataException($"A compile-server frame of {length} bytes is out of range.");
        var payload = new byte[length];
        stream.ReadExactly(payload);
        return new BinaryReader(new MemoryStream(payload, writable: false), System.Text.Encoding.UTF8);
    }
}
