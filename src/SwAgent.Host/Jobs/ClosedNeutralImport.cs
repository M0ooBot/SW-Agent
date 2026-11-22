using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Journal;
using SwAgent.Host.Connection;
using SwAgent.Host.Documents;
using SwAgent.Host.Journal;
using SwAgent.Internal;
using SwHiddenOpen;

namespace SwAgent.Host.Jobs;

/// <summary>Stages a standalone native part and verifies its solid by independently reopening it.</summary>
internal static class ClosedNeutralImport
{
    private const int Interconnect = (int)swUserPreferenceToggle_e.swMultiCAD_Enable3DInterconnect;
    private const int MaintainLinks = (int)swUserPreferenceToggle_e.swMultiCAD_3DInterconnectMaintainLinks;

    internal static double Stage(AttachedInstance instance, WorkerJournal journal, HiddenDoc<ModelDoc2> hidden,
        string snapshot, string stage, CancellationToken cancel, Action? beforeLoad = null, Action? afterLoad = null)
    {
        var app = (ISldWorks)instance.App;
        RequireEmpty(app);
        var privateSource = Path.Combine(Path.GetDirectoryName(snapshot)!, $"import-{Guid.NewGuid():N}.step");
        ClosedPartSnapshot.Copy(snapshot, privateSource);
        StepPartInput.RequireStandalone(privateSource, cancel);
        var privateState = FileFingerprint.Read(privateSource);
        var snapshotState = FileFingerprint.Read(snapshot);
        if (privateState.Identity == snapshotState.Identity || privateState.Sha256 != snapshotState.Sha256)
            throw new IOException("Could not verify the independent STEP work copy.");
        var title = Path.GetFileNameWithoutExtension(privateSource) + Path.GetExtension(stage);
        var preferences = new JournaledPreferences(new SldWorksSettings(app), journal);
        var volume = 0d;
        var identity = (instance.Pid, instance.Started);
        using (var gate = HiddenOpenLock.Enter(identity, _ => { }, cancel))
        {
            var pending = journal.BeforeNeutralImport(privateSource, title);
            ModelDoc2? model = null;
            try
            {
                gate.Repair(app.DocumentVisible, app.GetDocumentVisible, _ => { });
                var visibility = Enumerable.Range(1, 3).ToDictionary(type => type, app.GetDocumentVisible);
                gate.Record(type => visibility[type], pending.Id);
                try
                {
                    foreach (var type in visibility.Keys)
                        app.DocumentVisible(false, type);
                    preferences.With(PreferenceType.Toggle, Interconnect,
                        PreferenceEntry.ToJson(false), () => preferences.With(PreferenceType.Toggle,
                            MaintainLinks, PreferenceEntry.ToJson(false), LoadAndSave, cancel), cancel);
                }
                finally
                {
                    gate.Restore(type => visibility[type], app.DocumentVisible, app.GetDocumentVisible, _ => { });
                }
            }
            finally
            {
                try
                {
                    if (model is not null && IsSoleHiddenImport(app, model, title))
                        app.QuitDoc(title);
                    if (IsEmpty(app) && !HiddenOpenLock.NeedsRepair(identity) &&
                        !journal.Entries.OfType<PreferenceEntry>().Any(e => e.Preference is Interconnect or MaintainLinks))
                        journal.Restored(pending);
                }
                finally
                {
                    ComObjects.Release(model);
                }
            }

            void LoadAndSave()
            {
                var data = app.GetImportFileData(privateSource);
                try
                {
                    if (data is not ImportStepData options)
                        throw new IOException("SolidWorks did not supply STEP import settings.");
                    options.MapConfigurationData = false;
                    beforeLoad?.Invoke();
                    cancel.ThrowIfCancellationRequested();
                    RequireEmpty(app);
                    var errors = 0;
                    model = app.LoadFile4(privateSource, "r", data, ref errors) as ModelDoc2;
                    afterLoad?.Invoke();
                    if (errors != 0 || model is null || !IsSoleHiddenImport(app, model, title))
                        throw new IOException($"Unable to establish sole ownership of the hidden STEP import (SolidWorks error {errors}).");
                    cancel.ThrowIfCancellationRequested();
                    volume = Measure(model);
                    if (Path.Exists(stage))
                        throw new IOException("The private native stage is no longer vacant.");
                    var extension = model.Extension;
                    try
                    {
                        var warnings = 0;
                        if (!extension.SaveAs3(stage, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                            (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy),
                            null, null, ref errors, ref warnings) || errors != 0 || warnings != 0)
                            throw new IOException($"Could not stage a clean native part ({errors}/{warnings}).");
                    }
                    finally { ComObjects.Release(extension); }
                }
                finally { ComObjects.Release(data); }
            }
        }

        RequireEmpty(app);
        if (new SldWorksHiddenDocHost(app, instance.Pid, instance.Started).Dependencies(stage).Count != 0)
            throw new IOException("The staged native part has external dependencies.");
        var reopened = hidden.With(stage, Measure, cancel);
        RequireEmpty(app);
        if (Math.Abs(volume - reopened) > Math.Max(volume, reopened) * 1e-9 ||
            FileFingerprint.Read(privateSource) != privateState)
            throw new IOException("The native reopen did not verify the imported solid and unchanged STEP input.");
        return reopened;
    }

    internal static void RequireEmpty(ISldWorks app)
    {
        if (!IsEmpty(app))
            throw new IOException("Guarded STEP import requires an empty attached SolidWorks session so interruption recovery can identify possible leftover documents.");
    }

    private static bool IsEmpty(ISldWorks app)
    {
        var documents = ComObjects.AsArray(app.GetDocuments());
        try { return documents.Length == 0 && app.GetDocumentCount() == 0; }
        finally
        {
            foreach (var document in documents)
                ComObjects.Release(document);
        }
    }

    private static bool IsSoleHiddenImport(ISldWorks app, ModelDoc2 model, string expectedTitle)
    {
        var documents = ComObjects.AsArray(app.GetDocuments());
        try
        {
            return documents is [var only] && ReferenceEquals(only, model) && app.GetDocumentCount() == 1 && !model.Visible &&
                string.IsNullOrEmpty(model.GetPathName()) &&
                string.Equals(model.GetTitle(), expectedTitle, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            foreach (var document in documents)
                ComObjects.Release(document);
        }
    }

    private static double Measure(ModelDoc2 model)
    {
        if (model.GetType() != (int)swDocumentTypes_e.swDocPART || model is not PartDoc part)
            throw new IOException("The STEP import did not produce a standalone native part.");
        var bodies = ComObjects.AsArray(part.GetBodies2((int)swBodyType_e.swSolidBody, false));
        var extension = model.Extension;
        try
        {
            var mass = extension.GetMassProperties2(1, out var status, false) as double[];
            if (bodies.Length != 1 || mass is not { Length: > 3 } || !double.IsFinite(mass[3]) || mass[3] <= 0 ||
                status != (int)swMassPropertiesStatus_e.swMassPropertiesStatus_OK ||
                extension.ListExternalFileReferencesCount() != 0)
                throw new IOException("The imported model did not verify as one independent measurable solid.");
            return mass[3];
        }
        finally
        {
            ComObjects.Release(extension);
            foreach (var body in bodies)
                ComObjects.Release(body);
        }
    }
}
