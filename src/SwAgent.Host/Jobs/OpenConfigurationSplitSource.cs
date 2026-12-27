using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Sta;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Owns the exact live master observation between planning and publication.</summary>
internal sealed class OpenConfigurationSplitSource(ISldWorks app, ModelDoc2 model, UiDocumentScope ui,
    UiDocument document, ReadSessionNotices notices, WriteFileState disk, ConfigurationSplitOpenMaster evidence) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(11);
    private static readonly string[] ConfigurationNames = ["Default", "Long"];
    private static readonly HashSet<string> StockFeatureTypes = new(StringComparer.Ordinal)
    {
        "CommentsFolder", "FavoriteFolder", "HistoryFolder", "SelectionSetFolder", "SensorFolder",
        "LiveSectionFolder", "DocsFolder", "DetailCabinet", "NotesAreaFtrFolder", "SurfaceBodyFolder", "SolidBodyFolder",
        "EnvFolder", "AmbientLight", "DirectionLight", "InkMarkupFolder", "EqnFolder", "MaterialFolder",
        "RefPlane", "OriginProfileFeature",
    };
    [ThreadStatic] private static OpenConfigurationSplitSource? pending;
    private readonly long _started = Stopwatch.GetTimestamp();
    private string? _privateSave;

    internal ConfigurationSplitOpenMaster Evidence => evidence;

    internal static OpenConfigurationSplitSource Open(AttachedInstance instance, string path, WriteFileState disk,
        CancellationToken cancel)
    {
        var app = (ISldWorks)instance.App;
        if (!StepRevisionQualification.AllowsCapability(app.RevisionNumber(), ConfigurationSplitInspection.OpenWriteCapability))
            throw new IOException("The open split master requires the measured SolidWorks 2026 SP0 profile.");
        var candidate = app.GetOpenDocumentByName(path);
        UiDocumentScope? ui = new();
        ReadSessionNotices? notices = null;
        try
        {
            if (candidate is not ModelDoc2 model || model is not PartDoc || !model.Visible || model.IsOpenedReadOnly() ||
                !PathIdentity.Comparer.Equals(model.GetPathName(), path))
                throw new IOException("The exact visible writable split master is unavailable.");
            var document = ui.Identify(model);
            notices = new ReadSessionNotices(app, applicationEvents: false);
            var baseline = Measure(model, cancel);
            var evidence = new ConfigurationSplitOpenMaster(Guid.NewGuid().ToString("N"), baseline.Hash, "Default", baseline.Stamp, baseline.Dirty);
            var source = new OpenConfigurationSplitSource(app, model, ui, document, notices, disk, evidence);
            notices.Track(app, model, document, allModelItems: true, preparedSave: source.IsOwnCopy);
            source.RequireCurrent(cancel);
            candidate = null;
            ui = null;
            notices = null;
            return source;
        }
        finally
        {
            try { notices?.Dispose(); }
            finally
            {
                try { ui?.Dispose(); }
                finally { ComObjects.Release(candidate); }
            }
        }
    }

    internal void Offer(StaRunner sta)
    {
        Expire(pending?.Evidence.Token);
        pending = this;
        _ = ReleaseAfterDeadline(sta, Evidence.Token);
    }

    internal static OpenConfigurationSplitSource Take(ConfigurationSplitOpenMaster expected)
    {
        if (pending is not { } source || source.Evidence != expected)
            throw new IOException("The approved open master observation is no longer held by this worker.");
        pending = null;
        if (Stopwatch.GetElapsedTime(source._started) < Lifetime)
            return source;
        source.Dispose();
        throw new IOException("The approved open master observation expired before the split.");
    }

    private static void Expire(string? token)
    {
        if (pending is not { } source || source.Evidence.Token != token)
            return;
        pending = null;
        source.Dispose();
    }

    private static async Task ReleaseAfterDeadline(StaRunner sta, string token)
    {
        await Task.Delay(Lifetime).ConfigureAwait(false);
        try { await sta.RunAsync(() => Expire(token)).ConfigureAwait(false); }
        catch (ObjectDisposedException) { /* The owning STA has already stopped. */ }
    }

    internal void RequireCurrent(CancellationToken cancel, IReadOnlySet<string>? privatePaths = null)
    {
        cancel.ThrowIfCancellationRequested();
        var inventory = ui.Inventory(app);
        var active = ui.Active(app);
        if (!inventory.Contains(document) || inventory.Length > 2 || inventory.Any(item => item != document && !OwnHidden(item)) ||
            (active != document && (active is null || !inventory.Contains(active) || !OwnHidden(active))) ||
            ui.Identify(model) != document || !model.Visible || model.IsOpenedReadOnly() ||
            LivePartWritePreflight.ReadFile(document.Path) != disk)
            throw new IOException("The open master identity, saved bytes or exact visible inventory changed.");
        var current = Measure(model, cancel);
        if (current.Hash != evidence.ContentSha256 || current.Stamp != evidence.Stamp || current.Dirty != evidence.Dirty ||
            notices.Observation.Overflowed || notices.Notices.Any(notice => notice.Model == document.Identity))
            throw new IOException("The open master changed or lost native observation after planning.");

        bool OwnHidden(UiDocument item)
        {
            if (privatePaths?.Contains(item.Path) != true)
                return false;
            var candidate = app.GetOpenDocumentByName(item.Path);
            try { return candidate is ModelDoc2 privateModel && !privateModel.Visible && ui.Identify(privateModel) == item; }
            finally { ComObjects.Release(candidate); }
        }
    }

    internal OutputDirectory.OutputFile Capture(OutputDirectory group, string leaf, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel)
    {
        var target = Path.Combine(group.Path, leaf);
        RequireCurrent(cancel);
        group.RequireCurrent();
        Volatile.Write(ref _privateSave, target);
        try { LiveStepSource.SaveNativeCopy(model, target); }
        finally { Volatile.Write(ref _privateSave, null); }
        RequireCurrent(cancel);
        var archive = group.OpenForBackup(leaf);
        try
        {
            if (StepOutputInventory.Wire(archive.State.Identity) == disk.Identity)
                throw new IOException("The live split capture aliases the saved master.");
            hidden.With(target, copy =>
            {
                RequireCurrent(cancel, new HashSet<string>([target], PathIdentity.Comparer));
                var restored = Measure(copy, cancel);
                if (copy.Visible || !copy.IsOpenedReadOnly() || restored.Dirty || restored.Hash != evidence.ContentSha256)
                    throw new IOException("The independently reopened master capture differs from the original active or inactive live configuration.");
                return 0;
            }, cancel, allowedOpenWarnings: 0);
            RequireCurrent(cancel);
            if (archive.ReadCurrentState() != archive.State)
                throw new IOException("The independently verified live master capture changed.");
            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private bool IsOwnCopy(int kind, string path) =>
        kind == (int)swFileSaveTypes_e.swFileSaveAsCopy && PathIdentity.Comparer.Equals(Volatile.Read(ref _privateSave), path);

    private static (string Hash, int Stamp, bool Dirty) Measure(ModelDoc2 model, CancellationToken cancel)
    {
        if (model is not PartDoc part || !ComObjects.AsStrings(model.GetConfigurationNames()).Order(StringComparer.Ordinal)
            .SequenceEqual(["Default", "Long"]))
            throw new IOException("The open split profile requires independent Default and Long configurations.");
        var extension = model.Extension;
        try
        {
            ClosedPartStepExport.RequireConfiguration(model, extension, "Default");
            if (extension.NeedsRebuild2 != (int)swModelRebuildStatus_e.swModelRebuildStatus_FullyRebuilt ||
                extension.GetRenderMaterialsCount() != 0 || part.GetNamedEntitiesCount() != 0 ||
                extension.GetAnnotationCount() != 0 || extension.GetAttachmentCount() != 0 ||
                extension.GetOLEObjectCount((int)swOleObjectOptions_e.swOleObjectOptions_GetAll) != 0 ||
                extension.ListExternalFileReferencesCount() != 0 ||
                ComObjects.AsStrings(extension.GetDependencies(false, false, false, true, false)).Length != 0)
                throw new IOException("The open split master contains pending rebuilds, external references or unsupported appearance metadata.");
        }
        finally { ComObjects.Release(extension); }

        var instant = ReadModelState.Capture(model, full: true, cancel);
        var structure = LivePartStructure.Capture(model, cancel, compareRelations: true, alsoUnsuppressedIn: "Long");
        var modelingFeatures = structure.Features.Select(row => row.Split('|')).Where(row =>
            row.Length != 3 || !StockFeatureTypes.Contains(row[2])).ToArray();
        if (modelingFeatures.Any(row => row.Length != 3 || row[2] is not ("Boss" or "Extrusion" or "ProfileFeature")) ||
            modelingFeatures.Where(row => row[2] is "Boss" or "Extrusion").Select(row => row[1])
                .Distinct(StringComparer.Ordinal).ToArray() is not ["Boss-Extrude1"] ||
            modelingFeatures.Where(row => row[2] == "ProfileFeature").Select(row => row[1]).Distinct(StringComparer.Ordinal).Count() != 1)
            throw new IOException("The open split profile requires one supported planar sketch and one standalone extrusion.");
        var lengthNames = instant.Content!.Dimensions.Select(row => LocalName(row.Name)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        if (!lengthNames.Contains("D1@Boss-Extrude1", StringComparer.Ordinal) || instant.Configuration != "Default")
            throw new IOException("The open split master does not have the measured driving dimension in its active Default profile.");
        var configured = ConfigurationNames.Select(name =>
        {
            var configuration = model.GetConfigurationByName(name);
            try
            {
                if (configuration is not Configuration selected || selected.IsDerived())
                    throw new IOException($"The split configuration '{name}' is not independently editable.");
            }
            finally { ComObjects.Release(configuration); }
            return new
            {
                Name = name,
                Dimensions = lengthNames.Select(dimension => ReadDepth(model, dimension, name)).ToArray(),
                Properties = ReadModelContent.ReadProperties(model, name, cancel),
                Material = part.GetMaterialPropertyName2(name, out var database),
                Database = database,
            };
        }).ToArray();
        var activeContent = ClosedPartEditAct.ReadSolidContentHash(model, cancel);
        if (!instant.SameAs(ReadModelState.Capture(model, full: true, cancel)))
            throw new IOException("The active source changed during multi-configuration capture.");
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Active = activeContent,
            structure.Features,
            structure.Sketches,
            DimensionNames = lengthNames,
            Configurations = configured,
            Units = ComObjects.AsArray(model.GetUnits()),
            AngularUnits = ComObjects.AsArray(model.GetAngularUnits()),
            Appearance = ComObjects.AsArray(model.MaterialPropertyValues),
        })));
        return (hash, instant.Stamp, instant.Dirty);
    }

    private static string LocalName(string fullName)
    {
        var suffix = fullName.LastIndexOf('@');
        return suffix > fullName.IndexOf('@') ? fullName[..suffix] :
            throw new IOException("A configured dimension has no stable owning feature and document.");
    }

    private static double ReadDepth(ModelDoc2 model, string name, string configuration)
    {
        var raw = model.Parameter(name);
        try
        {
            return raw is Dimension dimension && LocalName(dimension.FullName) == name &&
                dimension.GetSystemValue3((int)swInConfigurationOpts_e.swSpecifyConfiguration, new[] { configuration })
                    is double[] { Length: 1 } values && double.IsFinite(values[0])
                ? values[0] : throw new IOException($"Could not read '{name}' in '{configuration}' without changing the active configuration.");
        }
        finally { ComObjects.Release(raw); }
    }

    public void Dispose()
    {
        try { notices.Dispose(); }
        finally
        {
            try { ui.Dispose(); }
            finally { ComObjects.Release(model); }
        }
    }
}
