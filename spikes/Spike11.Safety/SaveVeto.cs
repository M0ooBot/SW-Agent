using System.Security.Cryptography;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes;

namespace SwAgent.Spikes.Spike11;

/// <summary>
/// S0b: can a handler in an out-of-process COM event sink, on the same STA that makes the save call (as in the
/// worker), cancel a save of a dirty document by returning non-zero from <c>FileSaveNotify</c> (the API help's FileSavePreNotify) /
/// <c>FileSaveAsNotify2</c>, without any modal message? And can <c>DestroyNotify2</c> cancel a close? Each case
/// records the call's return, the events seen, the file's hash and time before and after, the dirty flag, and every
/// window SolidWorks showed meanwhile (an unexpected box is logged, then closed by the watch after 5 s so the run
/// cannot hang behind it).
/// </summary>
public static class SaveVeto
{
    private const int SwCommandsSave = 2; // swCommands_e.swCommands_Save (SolidWorks.Interop.swcommands)

    public static async Task Run(Probe p)
    {
        string dir = Path.Combine(p.Folder, "s0b");
        string a = Path.Combine(dir, "veto-a.SLDPRT");
        string b = Path.Combine(dir, "veto-b.SLDPRT");
        string c = Path.Combine(dir, "veto-c.SLDPRT");
        string asmPath = Path.Combine(dir, "veto-asm.SLDASM");
        string outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);
        await p.Run("s0b.build", app =>
        {
            p.BoxPart(app, a, 30, 20, 10);
            p.BoxPart(app, b, 20, 20, 20);
            p.BoxPart(app, c, 10, 10, 40);
            var asmDoc = p.NewAssembly(app);
            Probe.Add((AssemblyDoc)asmDoc, c, 0, 0, 0);
            asmDoc.EditRebuild3();
            Probe.SaveAs(asmDoc, asmPath);
            Probe.CloseAllOwn(app, p.Log);
        });
        p.Watch.CloseUnexpected = TimeSpan.FromSeconds(5);
        try
        {
            // 0 is the control: no veto, so the same call saves.
            foreach (int veto in new[] { 0, 1, -1 })
            {
                await SaveCase(p, veto, "IModelDoc2.Save3", a, (app, doc) =>
                {
                    int e = 0, w = 0;
                    bool ok = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref e, ref w);
                    return new { ok, errors = e, warnings = w };
                });
                await SaveCase(p, veto, "IModelDocExtension.SaveAs3 copy", a, (app, doc) =>
                {
                    string target = Path.Combine(outDir, $"copy-{veto}-{Guid.NewGuid():N}.SLDPRT");
                    int e = 0, w = 0;
                    bool ok = doc.Extension.SaveAs3(target, 0, (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, null, ref e, ref w);
                    return new { ok, errors = e, warnings = w, target, written = File.Exists(target) };
                });
                await SaveCase(p, veto, "IModelDocExtension.SaveAs3 STEP copy", a, (app, doc) =>
                {
                    string target = Path.Combine(outDir, $"copy-{veto}-{Guid.NewGuid():N}.STEP");
                    int e = 0, w = 0;
                    bool ok = doc.Extension.SaveAs3(target, 0, (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, null, ref e, ref w);
                    return new { ok, errors = e, warnings = w, target, written = File.Exists(target) };
                });
                await SaveCase(p, veto, "IModelDocExtension.SaveAs3 rename", a, (app, doc) =>
                {
                    string target = Path.Combine(outDir, $"renamed-{veto}-{Guid.NewGuid():N}.SLDPRT");
                    int e = 0, w = 0;
                    bool ok = doc.Extension.SaveAs3(target, 0, (int)swSaveAsOptions_e.swSaveAsOptions_Silent, null, null, ref e, ref w);
                    return new { ok, errors = e, warnings = w, target, written = File.Exists(target), pathNow = doc.GetPathName() };
                });
                await SaveCase(p, veto, "ISldWorks.RunCommand(swCommands_Save)", a, (app, doc) =>
                {
                    Probe.Activate(app, doc);
                    bool ok = app.RunCommand(SwCommandsSave, "");
                    return new { ok };
                });
                await SaveCase(p, veto, "assembly IModelDoc2.Save3 with the vetoed dirty component", c, (app, part) =>
                {
                    var asmDoc = Probe.Open(app, asmPath);
                    int e = 0, w = 0;
                    bool ok = asmDoc.Save3((int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_SaveReferenced), ref e, ref w);
                    return new { ok, errors = e, warnings = w, assemblyDirty = asmDoc.GetSaveFlag(), componentDirty = part.GetSaveFlag() };
                }, openAssemblyFirst: asmPath);
                await CloseCase(p, veto, "ISldWorks.CloseDoc", b, (app, title) => { app.CloseDoc(title); return null; });
                await CloseCase(p, veto, "ISldWorks.QuitDoc", b, (app, title) => { app.QuitDoc(title); return null; });
            }
        }
        finally { p.Watch.CloseUnexpected = null; }
        await p.Run("s0b.close", app => Probe.CloseAllOwn(app, p.Log));
    }

    /// <summary>The file's SHA-256 prefix, or "locked" when SolidWorks holds it without read sharing (the write time
    /// and size still tell a save).</summary>
    private static string Hash(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream))[..16];
        }
        catch (IOException) { return $"locked:{new FileInfo(path).Length}"; }
    }

    /// <summary>Opens <paramref name="path"/>, makes it dirty (a dimension, rebuilt), subscribes
    /// the veto, runs <paramref name="save"/>, and records what happened.</summary>
    private static async Task SaveCase(Probe p, int veto, string name, string path, Func<ISldWorks, ModelDoc2, object> save, string? openAssemblyFirst = null)
    {
        var before = new { hash = Hash(path), time = File.GetLastWriteTimeUtc(path) };
        int dialogs = p.Watch.Count;
        var result = await p.Run($"s0b.{name}", app =>
        {
            if (openAssemblyFirst is not null) Probe.Open(app, openAssemblyFirst);
            var doc = app.GetOpenDocumentByName(path) as ModelDoc2 ?? Probe.Open(app, path);
            var dimension = doc.Parameter("D1@Boss-Extrude1") as Dimension;
            dimension?.SetSystemValue3(dimension.SystemValue + 0.001, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
            doc.EditRebuild3();
            bool dirtyBefore = doc.GetSaveFlag();
            var events = new List<string>();
            var sink = (DPartDocEvents_Event)doc;
            int Pre(string file) { events.Add($"FileSaveNotify({Path.GetFileName(file)}) -> {veto}"); return veto; }
            int As2(string file) { events.Add($"FileSaveAsNotify2({Path.GetFileName(file)}) -> {veto}"); return veto; }
            int As(string file) { events.Add($"FileSaveAsNotify({Path.GetFileName(file)}) -> {veto}"); return veto; }
            int Post(int type, string file) { events.Add($"FileSavePostNotify({type}, {Path.GetFileName(file)})"); return 0; }
            int Cancelled() { events.Add("FileSavePostCancelNotify"); return 0; }
            sink.FileSaveNotify += Pre;
            sink.FileSaveAsNotify2 += As2;
            sink.FileSaveAsNotify += As;
            sink.FileSavePostNotify += Post;
            sink.FileSavePostCancelNotify += Cancelled;
            object? outcome;
            string? error = null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try { outcome = save(app, doc); }
            catch (Exception ex)
            {
                outcome = null;
                error = Probe.Describe(ex);
            }
            double seconds = clock.Elapsed.TotalSeconds;
            sink.FileSaveNotify -= Pre;
            sink.FileSaveAsNotify2 -= As2;
            sink.FileSaveAsNotify -= As;
            sink.FileSavePostNotify -= Post;
            sink.FileSavePostCancelNotify -= Cancelled;
            return new { dirtyBefore, outcome, error, seconds, events, dirtyAfter = doc.GetSaveFlag(), pathAfter = doc.GetPathName(), open = Probe.Docs(app) };
        });
        var after = new { hash = Hash(path), time = File.GetLastWriteTimeUtc(path) };
        await Task.Delay(600); // let the watch see a box that appears just after the call
        p.Log.Event("s0b.save", new { veto, name, path, result, before, after, fileChanged = before.hash != after.hash || before.time != after.time,
            dialogs = p.Watch.Since(dialogs) });
        await p.Run("s0b.reset", app => Probe.CloseAllOwn(app, p.Log));
    }

    private static async Task CloseCase(Probe p, int veto, string name, string path, Func<ISldWorks, string, object?> close)
    {
        int dialogs = p.Watch.Count;
        var result = await p.Run($"s0b.{name}", app =>
        {
            var doc = Probe.Open(app, path);
            var dimension = doc.Parameter("D1@Boss-Extrude1") as Dimension;
            dimension?.SetSystemValue3(dimension.SystemValue + 0.001, (int)swSetValueInConfiguration_e.swSetValue_InThisConfiguration, null);
            doc.EditRebuild3();
            bool dirtyBefore = doc.GetSaveFlag();
            string title = doc.GetTitle();
            var events = new List<string>();
            var sink = (DPartDocEvents_Event)doc;
            var appSink = (DSldWorksEvents_Event)app;
            int Destroy(int type) { events.Add($"DestroyNotify2({type}) -> {veto}"); return veto; }
            int FileClose(string file, int reason) { events.Add($"FileCloseNotify({Path.GetFileName(file)}, {reason})"); return veto; }
            sink.DestroyNotify2 += Destroy;
            appSink.FileCloseNotify += FileClose;
            string? error = null;
            try { close(app, title); }
            catch (Exception ex) { error = Probe.Describe(ex); }
            Probe.Collect();
            var still = app.GetOpenDocumentByName(path) as ModelDoc2;
            var state = new { stillOpen = still is not null, dirtyAfter = still?.GetSaveFlag(), visibleAfter = still?.Visible };
            try { sink.DestroyNotify2 -= Destroy; }
            catch (Exception ex) { events.Add("unsubscribe DestroyNotify2: " + Probe.Describe(ex)); }
            appSink.FileCloseNotify -= FileClose;
            return new { dirtyBefore, error, events, state };
        });
        await Task.Delay(600);
        p.Log.Event("s0b.close", new { veto, name, path, result, dialogs = p.Watch.Since(dialogs) });
        await p.Run("s0b.reset", app => Probe.CloseAllOwn(app, p.Log));
    }
}
