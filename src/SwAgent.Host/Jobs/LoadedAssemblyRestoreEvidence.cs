using System.Security.Cryptography;
using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Reads both loaded targets and verifies the separately retained native geometry before release.</summary>
internal static class LoadedAssemblyRestoreEvidence
{
    internal const string Dimension = "D1@Boss-Extrude1";
    [ThreadStatic] private static PendingAssembly? _pending;

    internal static void Remember(StepRestorePlan plan, AttachedInstance instance, CancellationToken cancel)
    {
        var assembly = plan.LoadedAssembly!;
        var files = plan.NativeBatch!.Files;
        var scope = new LiveAssemblyWriteScope(assembly.Path, files[0].Scope.Destination, files[1].Scope.Destination, instance);
        var identity = new UiDocumentScope();
        try
        {
            var observed = scope.WithOwnedAssembly((parent, _, _) => new PendingAssembly(
                assembly.Token, plan.Instance, identity, identity.Identify(parent), identity.Inventory((ISldWorks)instance.App)),
                cancel, allowReleased: plan.LoadedPrior?.Interrupted == true);
            _pending?.Dispose();
            _pending = observed;
        }
        catch
        {
            identity.Dispose();
            throw;
        }
    }

    internal static PendingAssembly Take(StepRestorePlan plan)
    {
        if (_pending is not { } pending || pending.Token != plan.LoadedAssembly?.Token || pending.Instance != plan.Instance)
            throw new IOException("The exact loaded assembly approval evidence is unavailable. Submit a fresh request.");
        _pending = null;
        return pending;
    }

    internal static WriteLoadedAssembly Capture(AttachedInstance instance, string parentPath,
        WriteNativeRestoreFile first, WriteNativeRestoreFile second, string firstArchive, string secondArchive,
        OutputDirectory verification, HiddenDoc<ModelDoc2> hidden, Guid token, CancellationToken cancel,
        WriteLoadedBatchPrior? previous = null, bool cleanParentProbe = false)
    {
#if !HOLD_OFF_PROBE
        if (cleanParentProbe)
            throw new IOException("The disposable clean-parent rehearsal is unavailable.");
#endif
        var scope = new LiveAssemblyWriteScope(parentPath, first.Scope.Destination, second.Scope.Destination, instance);
        return scope.WithOwnedAssembly((parent, firstModel, secondModel) =>
        {
            // Rebuilding a parent can set a clear save flag. Preserve this candidate's initially
            // dirty parent and refuse a clear one until it passes a no-displacement proof.
            var initial = ReadParent(parent, parentPath, cancel);
            if (!initial.Dirty && !cleanParentProbe)
                throw new IOException($"The referencing parent '{parentPath}' has a clear save flag. Its live and saved states must be independently established before any child can be released.");
            if (initial.Dirty && cleanParentProbe)
                throw new IOException($"The disposable rehearsal parent '{parentPath}' no longer has its initial clear save flag.");
            if (previous is { Interrupted: true } &&
                (previous.ParentDisk != initial.Disk || previous.ParentContentSha256 != initial.ContentSha256))
                throw new IOException($"The original protected parent '{parentPath}' changed after the interrupted restore.");
            var values = new[]
            {
                InspectChild(firstModel, first, firstArchive, previous?.First),
                InspectChild(secondModel, second, secondArchive, previous?.Second),
            };
            var mate = ReadMate(parent, first.Scope.Destination, values[0].LiveMetres,
                second.Scope.Destination, values[1].LiveMetres);
            if (ReadParent(parent, parentPath, cancel) != initial)
                throw new IOException($"The protected parent '{parentPath}' changed while its child archives were inspected.");
            return new WriteLoadedAssembly(parentPath, initial.Disk, initial.ContentSha256, initial.Stamp,
                initial.Dirty, mate, values[0], values[1], token);
        }, cancel, allowReleased: previous?.Interrupted == true);

        WriteLoadedAssemblyMember InspectChild(ModelDoc2 model, WriteNativeRestoreFile pair, string archive, WriteNativeRestoreFile? prior)
        {
            if (pair.Current is not { } current || pair.Archived is not { } archived ||
                LivePartWritePreflight.ReadFile(pair.Scope.Destination) != current ||
                LivePartWritePreflight.ReadFile(archive) != archived)
                throw new IOException($"'{pair.Scope.Destination}' must have an exact current file and sealed restore copy.");
            if (previous?.Interrupted == true && prior is not null && current != prior.Current &&
                current != prior.Archived! with { Identity = prior.Current!.Identity })
                throw new IOException($"'{pair.Scope.Destination}' has bytes outside the two earlier approved states.");
            using var live = CaptureChild(model, pair.Scope.Destination);
            if (live.Dirty)
                throw new IOException($"'{pair.Scope.Destination}' has unsaved changes. A loaded dirty child requires verified live replay before restore.");
            var stamp = model.GetUpdateStamp();
            using var disk = InspectNative(pair.Scope.Destination, current);
            using var desired = InspectNative(archive, archived);
            if (desired.Dirty)
                throw new IOException($"The sealed archive for '{pair.Scope.Destination}' could not be verified as clean.");
            var released = model.IsOpenedReadOnly();
            if (disk.Dirty || !disk.SameModel(live, (PartDoc)model) &&
                !(previous?.Interrupted == true && released && desired.SameModel(live, (PartDoc)model)))
                throw new IOException($"'{pair.Scope.Destination}' does not match either exact approved native state.");
            if (model.GetUpdateStamp() != stamp || model.GetSaveFlag() ||
                LivePartWritePreflight.ReadFile(pair.Scope.Destination) != current)
                throw new IOException($"'{pair.Scope.Destination}' changed while establishing both native states.");
            return new(live.Metres, live.NativeContentSha256(), stamp, desired.Metres, desired.NativeContentSha256(), released);
        }

        LivePartState InspectNative(string path, WriteFileState expected)
        {
            verification.RequireCurrent();
            var destination = Path.Combine(verification.Path, $"component-check-{Guid.NewGuid():N}{Path.GetExtension(path)}");
            if (LivePartWritePreflight.ReadFile(path) != expected)
                throw new IOException($"The component archive '{path}' changed before independent verification.");
            ClosedPartSnapshot.Copy(path, destination);
            var actual = LivePartWritePreflight.ReadFile(destination);
            if (actual.Identity == expected.Identity || actual.Length != expected.Length || actual.Sha256 != expected.Sha256 ||
                LivePartWritePreflight.ReadFile(path) != expected)
                throw new IOException($"The component copy of '{path}' did not preserve the observed bytes.");
            return hidden.With(destination, model => CaptureChild(model, path), cancel, allowedOpenWarnings: 0);
        }

        LivePartState CaptureChild(ModelDoc2 model, string path)
        {
            try { return LivePartState.Capture(model, Dimension, cancel, compareStrict: true); }
            catch (IOException error)
            {
                throw new IOException($"Could not verify the native state of '{path}'. {error.Message}", error);
            }
        }
    }

    internal static ParentEvidence ReadParent(ModelDoc2 parent, string path, CancellationToken cancel)
    {
        var read = ReadModelState.Capture(parent, full: true, cancel);
        var content = ReadParentContent(parent, read, cancel);
        if (parent.GetUpdateStamp() != read.Stamp || parent.GetSaveFlag() != read.Dirty)
            throw new IOException($"The protected parent '{path}' changed during native metadata inspection.");
        return new(LivePartWritePreflight.ReadFile(path), read.Stamp, read.Dirty, content);
    }

    internal static string ReadParentContent(ModelDoc2 parent, ReadModelState read, CancellationToken cancel,
        IReadOnlyDictionary<string, string>? componentNames = null)
    {
        var structure = LivePartStructure.Capture(parent, cancel, compareRelations: true);
        if (structure.Sketches.Length != 0)
            throw new IOException($"'{parent.GetPathName()}' contains assembly sketches outside the verified preserving parent scope.");
        var extension = parent.Extension;
        try
        {
            if (extension.GetRenderMaterialsCount() != 0)
                throw new IOException("The protected parent has render materials outside the verified archive scope.");
        }
        finally { ComObjects.Release(extension); }
        var native = read.Content!;
        var features = native.Features;
        var nativeFeatures = structure.Features;
        if (componentNames is not null)
        {
            if (componentNames.Keys.Any(name => features.Count(feature => feature == name) != 1 ||
                nativeFeatures.Count(row => row == $"0|{name}|Reference") != 1))
                throw new IOException("The exact private component name mapping is incomplete.");
            features = features.Select(name => componentNames.GetValueOrDefault(name, name)).Order(StringComparer.Ordinal).ToArray();
            nativeFeatures = nativeFeatures.Select(MapReference).ToArray();
        }
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            read.Configuration,
            Features = features,
            Dimensions = native.Dimensions.Select(LocalDimension),
            native.Properties,
            NativeFeatures = nativeFeatures,
            Units = ComObjects.AsArray(parent.GetUnits()),
            AngularUnits = ComObjects.AsArray(parent.GetAngularUnits()),
            Appearance = ComObjects.AsArray(parent.MaterialPropertyValues),
        })));

        string MapReference(string row)
        {
            var fields = row.Split('|');
            return fields is ["0", var name, "Reference"] && componentNames!.TryGetValue(name, out var original)
                ? $"0|{original}|Reference" : row;
        }

        static ReadModelContent.ReadDimension LocalDimension(ReadModelContent.ReadDimension dimension)
        {
            var last = dimension.Name.LastIndexOf('@');
            return last > dimension.Name.IndexOf('@') ? dimension with { Name = dimension.Name[..last] } : dimension;
        }
    }

    internal static string ReadMate(ModelDoc2 parent, string first, double firstDepth, string second, double secondDepth)
    {
        var mate = LoadedAssemblyMateEvidence.Read(parent, first, firstDepth, second, secondDepth);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(mate)));
    }

    internal sealed record ParentEvidence(WriteFileState Disk, int Stamp, bool Dirty, string ContentSha256);

    internal sealed record PendingAssembly(Guid Token, InstanceRef Instance, UiDocumentScope Identity,
        UiDocument Parent, UiDocument[] Documents) : IDisposable
    {
        internal void Require(ISldWorks app, ModelDoc2 parent)
        {
            if (Identity.Identify(parent) != Parent || !Identity.Inventory(app).ToHashSet().SetEquals(Documents))
                throw new IOException("The approved protected parent or loaded window identity changed.");
        }

        public void Dispose() => Identity.Dispose();
    }
}
