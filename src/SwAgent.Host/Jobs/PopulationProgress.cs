#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Host.Jobs;

/// <summary>Durable observations from the worker STA, independent of the terminal job reply.</summary>
internal sealed class PopulationProgress(Stream stream, Action flush) : IDisposable
{
    internal const string Leaf = "population-progress.jsonl";
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _disposed;
    internal JournalException? Fault { get; private set; }

    internal PopulationProgress(string path)
        : this(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }

    private PopulationProgress(FileStream file) : this(file, () => file.Flush(flushToDisk: true)) { }

    internal sealed class JournalException(string stage, string state, Exception error)
        : IOException($"Population progress {state} record failed at '{stage}': {error.Message}", error)
    {
        internal string Stage { get; } = stage;
    }

    internal void Record(string stage, string state, JsonObject? detail = null)
    {
        var entry = new JsonObject
        {
            ["stage"] = stage,
            ["state"] = state,
            ["elapsedMs"] = _clock.ElapsedMilliseconds,
            ["detail"] = detail?.DeepClone(),
        };
        if (Fault is not null)
            throw Fault;
        try
        {
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(entry, JsonSerializerOptions.Web));
            stream.WriteByte((byte)'\n');
            flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Fault = new JournalException(stage, state, error);
            throw Fault;
        }
    }

    internal void RecordGraph(string? phase, string path, AgentAssemblySnapshot graph)
    {
        Record($"assemblyGraph/{phase}", "readback", JsonSerializer.SerializeToNode(new
        {
            path, fingerprint = graph.Fingerprint(), graph,
            occurrenceTransformBits = graph.Components.Select(component => new
            {
                component.Identity, bits = component.Transform?.Select(DoubleBits).ToArray(),
            }).ToArray(),
            mateParameterBits = graph.Mates.Select(mate => new
            {
                mate.Identity, supported = AgentAssemblySnapshot.IsSupportedMate(mate),
                dimensionBits = mate.Dimensions.Select(DoubleBits).ToArray(),
                definitionBits = NumericDefinitionBits(mate.Definition),
            }).ToArray(),
            equationValueBits = graph.Equations.Select(equation => equation.Value is { } value ? DoubleBits(value) : null).ToArray(),
            featureDimensionBits = graph.Features?.Select(feature => feature.Dimensions.Select(DoubleBits).ToArray()).ToArray(),
        }, JsonSerializerOptions.Web)!.AsObject());
    }

    internal void RecordMateParameters(string? phase, string configuration, AssemblyMate mate, JsonArray endpoints)
    {
        Record($"assemblyGraph/{phase}/mateParameters", "readback", new JsonObject
        {
            ["configuration"] = configuration,
            ["mateIdentity"] = mate.Identity,
            ["mateName"] = mate.Name,
            ["endpoints"] = endpoints,
        });
    }

    internal static JsonNode? ReadMateParameters(MateEntity2 entity)
    {
        try
        {
            if (entity.EntityParams is not double[] { Length: > 0 and <= 32 } values)
                return null;
            // SolidWorks documents 0..2 as position in metres and 3..5 as direction.
            return JsonSerializer.SerializeToNode(new
            {
                values = values.Select(value => double.IsFinite(value) ? (object)value : value.ToString(CultureInfo.InvariantCulture)).ToArray(),
                bits = values.Select(DoubleBits).ToArray(),
            }, JsonSerializerOptions.Web);
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            return new JsonObject { ["hresult"] = error.ErrorCode };
        }
    }

    private static Dictionary<string, string>? NumericDefinitionBits(string? definition)
    {
        if (definition is null || !definition.StartsWith('{'))
            return null;
        using var document = JsonDocument.Parse(definition);
        return document.RootElement.EnumerateObject().Where(property => property.Value.ValueKind == JsonValueKind.Number)
            .ToDictionary(property => property.Name, property => DoubleBits(property.Value.GetDouble()), StringComparer.Ordinal);
    }

    private static string DoubleBits(double value) => BitConverter.DoubleToInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture);

    internal T Run<T>(string stage, Func<T> action)
    {
        Record(stage, "started");
        T result;
        try { result = action(); }
        catch (Exception error)
        {
            if (Fault is null)
                Record(stage, "failed", new JsonObject { ["error"] = error.Message });
            throw;
        }
        Record(stage, "returned");
        return result;
    }

    internal void Run(string stage, Action action) => Run(stage, () =>
    {
        action();
        return true;
    });

    internal T RunMutation<T>(string stage, Action requireAuthority, Func<T> mutate) => Run(stage, () =>
    {
        requireAuthority();
        return mutate();
    });

    internal void RunMutation(string stage, Action requireAuthority, Action mutate) => RunMutation(stage, requireAuthority, () =>
    {
        mutate();
        return true;
    });

    internal void VerifyAndClose(string stage, Action requireAuthority)
    {
        Record(stage, "returned");
        try { Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Fault = new JournalException(stage, "close", error);
            throw Fault;
        }
        requireAuthority();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { stream.Dispose(); }
        catch (IOException) when (Fault is not null) { }
    }
}
#endif
