using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Host.Verification;

namespace SwAgent.Host.Jobs;

internal sealed record MeasurementState(AgentDocumentState Document, long MutationEpoch, string? Token)
{
    internal JsonObject ToJson() => new()
    {
        ["documentRef"] = Document.DocumentRef,
        ["configuration"] = Document.Configuration,
        ["stamp"] = Document.Stamp,
        ["dirty"] = Document.Dirty,
        ["stateToken"] = Token,
    };
}

internal sealed class StaleMeasurementException(string expected, MeasurementState? observed, string reason)
    : IOException($"The measured document state is stale. {reason} Rerun sw_query with observeDocument, then plan and submit the write again.")
{
    internal JobFinding Finding(string target) => new("staleState", target, new JsonObject
    {
        ["expectedState"] = expected,
        ["observed"] = observed is null ? null : (observed with { Token = null }).ToJson(),
    }.ToJsonString());
}

internal static partial class AgentDocuments
{
    internal sealed class UnavailableDocumentException(string message) : IOException(message);
    internal sealed class InconsistentMeasurementException(string message) : IOException(message);

    private static readonly byte[] MeasurementKey = RandomNumberGenerator.GetBytes(32);

    internal static MeasurementState Measure(ISldWorks app, AgentDocument document, string generation)
    {
        if (document.Model is not PartDoc || document.State.Configuration is null)
            throw new IOException("A document observation requires an open part with a readable active configuration.");

        var registry = Attach(app);
        var reference = document.State.DocumentRef;
        if (!registry.Measurements.TryGetValue(reference, out var witness))
        {
            var id = Guid.NewGuid();
            var notices = new ReadSessionNotices(app, trackSession: false);
            try
            {
                notices.Track(app, document.Model, new(document.State.Path, document.State.Title, id),
                    allModelItems: true, preparedSave: static (kind, _) => kind == (int)swFileSaveTypes_e.swFileSaveAsCopy,
                    trackPartUi: false);
                registry.Measurements.Add(reference, witness = new(notices, id, Guid.NewGuid()));
            }
            catch
            {
                DisposeMeasurement(new(notices, id, Guid.Empty));
                throw;
            }
        }

        var epoch = witness.Notices.ModelEpoch(witness.Id);
        var current = Observe(app, document.Model);
        if (current.DocumentRef != reference || witness.Notices.ModelEpoch(witness.Id) != epoch)
            throw new InconsistentMeasurementException("The live part changed during observation. Inspect it and rerun the query.");
        return new(current, epoch, MeasurementToken(current, epoch, witness.Lease, generation));
    }

    internal static MeasurementState RequireMeasurement(ISldWorks app, AgentDocument? document, AgentWriteRequest request)
    {
        var expected = request.ExpectedState ?? throw new InvalidOperationException("Missing expected document state.");
        if (document is null)
            throw new StaleMeasurementException(expected, null, "The write target does not resolve to the measured live part.");
        var current = document.State;
        MeasurementState observed;
        try
        {
            observed = Attach(app).Measurements.ContainsKey(current.DocumentRef) &&
                document.Model is PartDoc && current.Configuration is not null
                ? Measure(app, document, request.WorkerGeneration) : new MeasurementState(current, 0, null);
        }
        catch (IOException error) when (error is InconsistentMeasurementException or UnavailableDocumentException)
        {
            throw new StaleMeasurementException(expected, null, "The target could not be observed consistently.");
        }
        if (observed.Document != current || observed.Token != expected ||
            request.ActiveConfiguration is { } configuration && observed.Document.Configuration != configuration)
            throw new StaleMeasurementException(expected, observed, "The current identity, configuration or model state differs from the observation.");
        return observed;
    }

    internal static string MeasurementToken(AgentDocumentState document, long epoch, Guid lease, string generation)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            document,
            epoch,
            lease,
            generation,
        });
        return "state:" + Convert.ToHexStringLower(HMACSHA256.HashData(MeasurementKey, payload));
    }

    private static void DisposeMeasurement(MeasurementWitness witness)
    {
        try { witness.Notices.Dispose(); }
        catch (Exception error) when (error is COMException or InvalidComObjectException or System.Reflection.TargetInvocationException)
        {
            // The part or its SolidWorks instance may have closed before event handlers were detached.
        }
    }

    private sealed record MeasurementWitness(ReadSessionNotices Notices, Guid Id, Guid Lease);
}
