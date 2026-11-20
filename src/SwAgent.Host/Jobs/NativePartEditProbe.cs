#if HOLD_OFF_PROBE
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Proves a native model edit and copy save on a Host-owned detached fixture, without publication.</summary>
internal static class NativePartEditProbe
{
    private const string DimensionName = "D1@Boss-Extrude1";

    internal static JsonObject Run(SldWorksHiddenDocHost host, HiddenDoc<ModelDoc2> hidden, string source,
        FileObjectIdentity sourceIdentity, CancellationToken cancel)
    {
        if (host.OpenDocuments().Count != 0 || host.Dependencies(source).Count != 0)
            throw new IOException("The probe requires an empty SolidWorks instance and an independent prepared part.");
        var work = Path.Combine(Path.GetDirectoryName(source)!, "native-edit-" + Guid.NewGuid().ToString("N"));
        var output = Path.Combine(work, "edited" + Path.GetExtension(source));
        using var observed = ClosedPartSnapshot.Capture(source, sourceIdentity, work, cancel);
        var before = hidden.With(observed.Snapshot, model =>
        {
            VerifyFile(model, observed.Snapshot);
            var dimension = FindDimension(model);
            double original;
            try
            {
                original = ReadDepth(dimension);
                var expected = original + 0.005;
                RequireOriginal();
                var status = dimension.SetSystemValue3(expected, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
                var rebuilt = model.EditRebuild3();
                if (status != 0 || !rebuilt || Math.Abs(ReadDepth(dimension) - expected) > 1e-10)
                    throw new IOException($"Private depth edit failed (status {status}, rebuilt {rebuilt}).");
            }
            finally { ComObjects.Release(dimension); }

            VerifyFile(model, observed.Snapshot);
            RequireOriginal();
            if (Path.Exists(output))
                throw new IOException("The private native output already exists.");
            var extension = model.Extension;
            try
            {
                int errors = 0, warnings = 0;
                var saved = extension.SaveAs3(output, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                    (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy),
                    null, null, ref errors, ref warnings);
                if (!saved || errors != 0 || warnings != 0 || !File.Exists(output))
                    throw new IOException($"Private native SaveAs copy failed (saved {saved}, errors {errors}, warnings {warnings}).");
            }
            finally { ComObjects.Release(extension); }
            VerifyFile(model, observed.Snapshot);
            return original;
        }, cancel);

        if (host.OpenDocuments().Count != 0 || host.Dependencies(output).Count != 0)
            throw new IOException("The private native copy did not retain independent reference ownership.");
        var staged = FileFingerprint.Read(output);
        if (staged.Identity == observed.Baseline.Identity || staged.Identity == observed.BackupState.Identity ||
            staged.Identity == observed.SnapshotState.Identity || staged.Sha256 == observed.Baseline.Sha256)
            throw new IOException("The staged file did not receive an independent identity and changed content.");
        var persisted = hidden.With(output, model =>
        {
            VerifyFile(model, output);
            var dimension = FindDimension(model);
            try { return ReadDepth(dimension); }
            finally { ComObjects.Release(dimension); }
        }, cancel);
        if (Math.Abs(persisted - (before + 0.005)) > 1e-10 || host.OpenDocuments().Count != 0)
            throw new IOException("The staged file did not persist the expected edit or leave the instance empty.");
        observed.VerifyCopies();
        RequireOriginal();
        if (FileFingerprint.Read(output) != staged)
            throw new IOException("The staged file changed while its persisted dimension was measured.");
        return new()
        {
            ["summary"] = "Verified a native depth edit in an independently reopened private part copy.",
            ["source"] = source,
            ["sourceHash"] = observed.Baseline.Sha256,
            ["staged"] = output,
            ["stagedHash"] = staged.Sha256,
            ["depthBeforeMetres"] = before,
            ["depthReopenedMetres"] = persisted,
        };

        void RequireOriginal()
        {
            cancel.ThrowIfCancellationRequested();
            if (!observed.VerifySource(cancel).IsUnchanged(observed.Baseline))
                throw new IOException("Continuous observation rejected a change to the original closed source.");
        }
    }

    private static void VerifyFile(ModelDoc2 model, string path)
    {
        ClosedPartStepExport.RequireOwnedPart(model, path);
        if (!string.Equals(KitReader.ActiveConfigurationOf(model, DocType.Part), "Default", StringComparison.Ordinal))
            throw new IOException("The isolated part did not remain in Default configuration.");
    }

    private static Dimension FindDimension(ModelDoc2 model) =>
        model.Parameter(DimensionName) as Dimension ??
            throw new IOException("The prepared part does not contain the expected extrusion depth.");

    private static double ReadDepth(Dimension dimension) =>
        dimension.GetSystemValue3((int)swInConfigurationOpts_e.swThisConfiguration, null)
            is double[] { Length: 1 } values && double.IsFinite(values[0]) ? values[0] :
            throw new IOException("The extrusion depth could not be measured.");
}
#endif
