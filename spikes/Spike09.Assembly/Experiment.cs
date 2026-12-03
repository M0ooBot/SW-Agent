using System.Text.Json;
using System.Security.Cryptography;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Spikes.Spike06.Worker;

namespace SwAgent.Spikes.Spike09;

internal sealed partial class Experiment(SwSession session, JsonLog log, string folder)
{
    private readonly HashSet<string> _untitled = new(StringComparer.OrdinalIgnoreCase);
    private const string DirtyMarker = "X3UnsavedChildSketch";
    private const double Tolerance = 1e-9;
    private static readonly string[] CopyPartNames = ["Anchor.SLDPRT", "Follower.SLDPRT"];

    internal Task<bool> GenerateQualificationFamily() => RunOwned(app =>
    {
        if (Snap.Of(app).Documents.Count != 0 || Directory.EnumerateFileSystemEntries(folder).Any())
            throw new IOException("Fixture generation needs the exact empty owned process and directory.");
        using var com = new ComScope();
        Drive(app, CreateFixture(app, com), com, verifyMotion: false);
        return true;
    });

    public async Task Run(int number)
    {
        if (number == 5)
        {
            await HeldOffMate();
            return;
        }
        if (number == 3)
        {
            await Identity();
            return;
        }
        await RunOwned(app =>
        {
            using var com = new ComScope();
            if (number == 1)
            {
                Untitled(app, com);
                return true;
            }
            if (number == 8)
            {
                LockLifetime(app);
                return true;
            }
            var fixture = CreateFixture(app, com);
            switch (number)
            {
                case 2: CopyProbe(app, fixture, com); break;
                case 4: DirtyFlags(app, fixture, com); break;
                case 6: Interference(app, fixture, com); break;
                case 7: Drive(app, fixture, com); break;
            }
            return true;
        });
        if (number == 2) await RunOwned(app => { VerifyCopies(app); return true; });
    }

    private Task<T> RunOwned<T>(Func<ISldWorks, T> work) => session.Run(app =>
    {
        var snapshot = Snap.Of(app);
        if (snapshot.Pid != session.Pid || OwnDocuments.ForeignOrUnknown(snapshot) is not { Count: 0 })
            throw new InvalidOperationException("The intended SolidWorks PID or its fixture ownership could not be verified.");
        return work(app);
    });

    private ModelDoc2 New(ISldWorks app, string template, ComScope com)
    {
        var doc = com.Add(app.NewDocument(template, 0, 0, 0) as ModelDoc2)
            ?? throw new InvalidOperationException($"NewDocument failed for {template}.");
        _untitled.Add(doc.GetTitle());
        OwnDocuments.ClaimUntitled(session.Pid, doc.GetTitle());
        return doc;
    }

    private ModelDoc2 Part(ISldWorks app, string name, ComScope com)
    {
        var part = New(app, SwInstalls.PartTemplate(session.Version), com);
        ModelEdits.AddSketchAndBoss(part, 0, 0, 20, 25);
        var save = Save(part, Path.Combine(folder, name + ".SLDPRT"));
        RequireSave(save);
        return part;
    }

    private sealed record Fixture(ModelDoc2 Doc, ModelDoc2 Anchor, ModelDoc2 Driver, ModelDoc2 Follower);

    private Fixture CreateFixture(ISldWorks app, ComScope com) =>
        new(NewAssemblyAfterParts(app, com, out var anchor, out var driver, out var follower), anchor, driver, follower);

    private ModelDoc2 NewAssemblyAfterParts(ISldWorks app, ComScope com, out ModelDoc2 anchor, out ModelDoc2 driver, out ModelDoc2 follower)
    {
        anchor = Part(app, "Anchor", com);
        driver = Part(app, "Drive", com);
        follower = Part(app, "Follower", com);
        return New(app, SwInstalls.AssemblyTemplate(session.Version), com);
    }

    private static ModelDoc2 Open(ISldWorks app, string path, ComScope com)
    {
        var result = Docs.Open(app, path, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
        if (!result.Ok) throw new InvalidOperationException($"Open failed for {path}, status {result.Errors}.");
        return com.Add(Docs.Find(app, path)) ?? throw new InvalidOperationException($"Cannot find {path} after open.");
    }

    private static void Activate(ISldWorks app, ModelDoc2 doc, ComScope com)
    {
        int errors = 0;
        var active = com.Add(app.ActivateDoc3(doc.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors));
        if (active is not ModelDoc2 current || current.GetTitle() != doc.GetTitle())
            throw new InvalidOperationException($"Could not activate {doc.GetTitle()}, status {errors}.");
    }

    private sealed record SaveResult(string Destination, bool Ok, int Errors, int Warnings, bool FileExists);
    private static SaveResult Save(ModelDoc2 doc, string path, bool copy = false)
    {
        using var com = new ComScope();
        int errors = 0, warnings = 0;
        var options = swSaveAsOptions_e.swSaveAsOptions_Silent | (copy ? swSaveAsOptions_e.swSaveAsOptions_Copy : 0);
        bool ok = com.Add(doc.Extension).SaveAs3(path, (int)swSaveAsVersion_e.swSaveAsCurrentVersion, (int)options,
            null, null, ref errors, ref warnings);
        return new SaveResult(path, ok, errors, warnings, File.Exists(path));
    }

    private static void RequireSave(SaveResult save)
    {
        if (!save.Ok || save.Errors != 0 || !save.FileExists)
            throw new InvalidOperationException($"SaveAs3 failed: {save}.");
    }

    private void Untitled(ISldWorks app, ComScope com)
    {
        var part = New(app, SwInstalls.PartTemplate(session.Version), com);
        ModelEdits.AddSketchAndBoss(part, 0, 0, 20, 25);
        var assembly = New(app, SwInstalls.AssemblyTemplate(session.Version), com);
        var api = (AssemblyDoc)assembly;
        string title = part.GetTitle();
        string path = part.GetPathName();
        log.Event("untitled.try", new { api = "AddComponent5", title, path });
        var inserted = com.Add(api.AddComponent5(title, 0, "", false, "", 0, 0, 0));
        if (inserted is null)
        {
            log.Event("untitled.try", new { api = "AddComponent4", title, path });
            inserted = com.Add(api.AddComponent4(title, "", 0, 0, 0));
        }
        var model = com.Add(inserted?.GetModelDoc2() as ModelDoc2);
        var before = inserted is null ? null : new { inserted.Name2, Path = inserted.GetPathName(), modelTitle = model?.GetTitle(), modelPath = model?.GetPathName() };
        log.Event("untitled.insert", new { title, path, inserted = before });
        Require(path.Length == 0 && part.GetPathName().Length == 0, "The fixture part was unexpectedly saved during insertion.");
        if (inserted is null)
        {
            Require(api.GetComponentCount(false) == 0, "Insertion returned null but left an occurrence.");
            return;
        }
        Require(api.GetComponentCount(false) == 1 && model?.GetTitle() == title && model.GetPathName().Length == 0,
            "The result was not the single intended untitled part occurrence.");
        var first = Save(assembly, Path.Combine(folder, "BeforeParts.SLDASM"), copy: true);
        log.Event("untitled.assemblyFirst", new { first, part = State(part), assembly = State(assembly), componentPath = inserted.GetPathName() });
        var partSave = Save(part, Path.Combine(folder, "FirstSavedPart.SLDPRT"));
        log.Event("untitled.partSave", new { partSave, part = State(part), componentPath = inserted.GetPathName() });
        var assemblySave = Save(assembly, Path.Combine(folder, "AfterParts.SLDASM"));
        log.Event("untitled.assemblyAfterParts", new { assemblySave, assembly = State(assembly), componentPath = inserted.GetPathName() });
        RequireSave(partSave);
        RequireSave(assemblySave);
        Require(string.Equals(inserted.GetPathName(), partSave.Destination, StringComparison.OrdinalIgnoreCase),
            "The occurrence did not remap to the newly saved part.");
    }

    private static Component2 Insert(ModelDoc2 assembly, ModelDoc2 part, ComScope com, double x = 0)
    {
        string path = part.GetPathName();
        return com.Add(((AssemblyDoc)assembly).AddComponent5(path, 0, "", false, "", x, 0, 0))
            ?? throw new InvalidOperationException($"AddComponent5 refused {path}.");
    }

    private static Feature Plane(ModelDoc2 doc, int index, ComScope com)
    {
        var planes = ModelReads.Tree(doc).Where(feature => feature.Type == "RefPlane").Take(3).ToArray();
        return ModelEdits.Find(doc, planes[index].Name, com)
            ?? throw new InvalidOperationException($"Cannot find plane {index} on {doc.GetTitle()}.");
    }

    private static Feature OccurrencePlane(Component2 component, int index, ComScope com)
    {
        var doc = com.Add(component.GetModelDoc2() as ModelDoc2)
            ?? throw new InvalidOperationException($"Unresolved component {component.Name2}.");
        return com.Add(component.FeatureByName(Plane(doc, index, com).Name))
            ?? throw new InvalidOperationException($"Cannot resolve occurrence plane {index} for {component.Name2}.");
    }

    private static Feature Mate(ModelDoc2 doc, Feature left, Feature right, swMateType_e type, ComScope com,
        double angle = 0, swMateAlign_e align = swMateAlign_e.swMateAlignCLOSEST)
    {
        doc.ClearSelection2(true);
        try
        {
            if (!left.Select2(false, 1) || !right.Select2(true, 1))
                throw new InvalidOperationException($"Failed to select {left.Name} and {right.Name} for {type}.");
            int previousCount = Mates(doc, com).Count;
            var mate = com.Add(((AssemblyDoc)doc).AddMate5((int)type, (int)align, false,
                0, 0, 0, 0, 0, angle, angle, angle, false, false, 0, out int status));
            if (mate is null || status != (int)swAddMateError_e.swAddMateError_NoError)
                throw new InvalidOperationException($"AddMate5 {type} returned {(swAddMateError_e)status}, mate present: {mate is not null}.");
            var features = Mates(doc, com);
            if (features.Count != previousCount + 1)
                throw new InvalidOperationException($"The {type} mate does not appear as a single new feature.");
            return features[^1];
        }
        finally { doc.ClearSelection2(true); }
    }

    private static object State(ModelDoc2 doc) =>
        new { title = doc.GetTitle(), path = doc.GetPathName(), stamp = doc.GetUpdateStamp(), dirty = doc.GetSaveFlag(), doc.Visible };

    private static object State(Fixture fixture) =>
        new { assembly = State(fixture.Doc), anchor = State(fixture.Anchor), driver = State(fixture.Driver), follower = State(fixture.Follower) };

    private static string Hash(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private string[] FileHashes() => Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
        .Where(path => !Path.GetFileName(path).StartsWith("~$", StringComparison.Ordinal) &&
            Path.GetExtension(path).ToUpperInvariant() is ".SLDPRT" or ".SLDASM")
        .Order(StringComparer.OrdinalIgnoreCase).Select(path => $"{Path.GetFileName(path)}:{Hash(path)}").ToArray();

    private void CopyProbe(ISldWorks app, Fixture f, ComScope com)
    {
        var anchor = Insert(f.Doc, f.Anchor, com);
        var follower = Insert(f.Doc, f.Follower, com, 0.10);
        string source = Path.Combine(folder, "Source.SLDASM");
        RequireSave(Save(f.Doc, source));
        var baseline = FileHashes();
        var cleanBefore = State(f);
        Require(!f.Doc.GetSaveFlag() && !f.Follower.GetSaveFlag(), "The source and follower must start clean.");
        string clean = Path.Combine(folder, "CleanCopy.SLDASM");
        var cleanCopy = Save(f.Doc, clean, copy: true);
        log.Event("copy.clean", new { before = cleanBefore, after = State(f), cleanCopy, hashesBefore = baseline, hashesAfter = FileHashes() });
        RequireSave(cleanCopy);
        Require(Same(cleanBefore, State(f)) && OriginalFilesEqual(baseline), "Clean copy changed source documents or their saved bytes.");

        Activate(app, f.Follower, com);
        string marker = ModelEdits.AddSketch(f.Follower, 27, 31, 10);
        if (!ModelEdits.Rename(f.Follower, marker, DirtyMarker))
            throw new InvalidOperationException("Could not set the unsaved child marker.");
        Activate(app, f.Doc, com);
        var mate = Mate(f.Doc, OccurrencePlane(anchor, 0, com), OccurrencePlane(follower, 0, com), swMateType_e.swMateCOINCIDENT, com);
        mate.Name = "X3UnsavedMate";
        var dirtyBefore = State(f);
        Require(f.Doc.GetSaveFlag() && f.Follower.GetSaveFlag(), "The dirty-copy fixture requires a dirty source and follower.");
        string dirty = Path.Combine(folder, "DirtyCopy.SLDASM");
        var dirtyCopy = Save(f.Doc, dirty, copy: true);
        log.Event("copy.dirty", new { before = dirtyBefore, after = State(f), dirtyCopy, hashesAfter = FileHashes() });
        RequireSave(dirtyCopy);
        Require(Same(dirtyBefore, State(f)) && OriginalFilesEqual(baseline), "Dirty copy changed source documents or their saved bytes.");

        var open = Docs.Open(app, dirty, swOpenDocOptions_e.swOpenDocOptions_Silent | swOpenDocOptions_e.swOpenDocOptions_ReadOnly);
        var witness = CopyWitness(app, dirty, com);
        log.Event("copy.reopenLoaded", new { open, witness });
        Require(open.Ok && open.Errors == 0, "The dirty copy did not reopen in the loaded source session.");
        CheckCopy(witness, expectMate: true, expectLiveChildEdit: true);
    }

    private bool OriginalFilesEqual(string[] baseline) => baseline.All(FileHashes().Contains);

    private static bool Same(object before, object after) => JsonSerializer.Serialize(before) == JsonSerializer.Serialize(after);

    private sealed record CopyOccurrence(string Name, string Path, bool? LiveDirty, bool ChildHasUnsavedSketch);
    private sealed record CopyMate(string Name, string Type, int Error);
    private sealed record CopyState(object Assembly, CopyOccurrence[] Dependencies, CopyMate[] Mates);

    private static CopyState CopyWitness(ISldWorks app, string path, ComScope com)
    {
        var doc = com.Add(Docs.Find(app, path)) ?? throw new InvalidOperationException($"Copy {path} is not open.");
        var components = com.Add(((AssemblyDoc)doc).GetComponents(false)) as object[] ?? [];
        return new CopyState(State(doc), components.Select(item =>
            {
                var component = com.Add((Component2)item);
                var model = com.Add(component.GetModelDoc2() as ModelDoc2);
                return new CopyOccurrence(component.Name2, component.GetPathName(), model?.GetSaveFlag(),
                    model is not null && ModelReads.Tree(model).Any(row => row.Name == DirtyMarker));
            }).ToArray(),
            Mates(doc, com).Select(feature => new CopyMate(feature.Name, feature.GetTypeName2(), feature.GetErrorCode2(out _))).ToArray());
    }

    private void VerifyCopies(ISldWorks app)
    {
        foreach (bool dirty in new[] { false, true })
        {
            CloseFixtures(app);
            var empty = Snap.Of(app);
            Require(empty.Readable && empty.Documents.Count == 0, "Expected an empty session before independent copy verification.");
            using var com = new ComScope();
            string path = Path.Combine(folder, dirty ? "DirtyCopy.SLDASM" : "CleanCopy.SLDASM");
            _ = Open(app, path, com);
            var witness = CopyWitness(app, path, com);
            log.Event("copy.reopenFromDisk", new { dirty, witness, hashes = FileHashes() });
            CheckCopy(witness, expectMate: dirty, expectLiveChildEdit: false);
        }
    }

    private void CheckCopy(CopyState witness, bool expectMate, bool expectLiveChildEdit)
    {
        var expected = CopyPartNames.Select(name => Path.Combine(folder, name));
        var paths = witness.Dependencies.Select(dep => dep.Path).Order(StringComparer.OrdinalIgnoreCase);
        Require(paths.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase), "The copy does not resolve both original component paths.");
        foreach (var dependency in witness.Dependencies)
        {
            bool edited = expectLiveChildEdit && Path.GetFileName(dependency.Path).Equals("Follower.SLDPRT", StringComparison.OrdinalIgnoreCase);
            Require(dependency.LiveDirty == edited && dependency.ChildHasUnsavedSketch == edited,
                $"Unexpected dirty state or sketch witness in {dependency.Name}.");
        }
        Require(expectMate ? witness.Mates is [{ Name: "X3UnsavedMate", Type: "MateCoincident", Error: 0 }] : witness.Mates.Length == 0,
            "The reopened copy did not preserve the expected mate inventory.");
    }

    private void DirtyFlags(ISldWorks app, Fixture f, ComScope com)
    {
        _ = app;
        var beforeInsert = State(f);
        object ChildState() => new[] { State(f.Anchor), State(f.Driver), State(f.Follower) };
        var children = ChildState();
        Require(!f.Anchor.GetSaveFlag() && !f.Driver.GetSaveFlag() && !f.Follower.GetSaveFlag(), "Parts did not start clean.");
        var hashes = FileHashes();
        var anchor = Insert(f.Doc, f.Anchor, com);
        var follower = Insert(f.Doc, f.Follower, com, 0.10);
        var afterInsert = State(f);
        Require(Same(children, ChildState()), "The insertion changed a part document state.");
        var feature = Mate(f.Doc, OccurrencePlane(anchor, 0, com), OccurrencePlane(follower, 0, com), swMateType_e.swMateCOINCIDENT, com);
        log.Event("dirty.operations", new { beforeInsert, afterInsert, afterMate = State(f), mate = feature.Name, hashes, afterHashes = FileHashes() });
        Require(Same(children, ChildState()) && hashes.SequenceEqual(FileHashes(), StringComparer.Ordinal), "The mate changed a part state or saved bytes.");
        Require(f.Doc.GetSaveFlag() && feature.GetErrorCode2(out bool warning) == 0 && !warning, "The assembly mate did not leave a healthy dirty assembly.");
    }

    private async Task HeldOffMate()
    {
        string path = Path.Combine(folder, "HeldMate.SLDASM");
        var names = await RunOwned(app =>
        {
            using var com = new ComScope();
            var anchorPart = Part(app, "Anchor", com);
            var followerPart = Part(app, "Follower", com);
            var doc = New(app, SwInstalls.AssemblyTemplate(session.Version), com);
            var anchor = Insert(doc, anchorPart, com);
            var follower = Insert(doc, followerPart, com, 0.10);
            RequireSave(Save(doc, path));
            return (Anchor: anchor.Name2, Follower: follower.Name2);
        }).WaitAsync(TimeSpan.FromMinutes(2));
        log.Event("hold.fixtureReady", new { path, names });
        nint frame = checked((nint)session.FrameHwnd);
        OwnedFrame.Show(session.Pid, frame);
        bool original = await RunOwned(app => app.CommandInProgress).WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await RunOwned(app =>
            {
                using var com = new ComScope();
                var doc = com.Add(Docs.Find(app, path)) ?? throw new InvalidOperationException("Held-off assembly is not open.");
                var asm = (AssemblyDoc)doc;
                var anchor = com.Add(asm.GetComponentByName(names.Anchor)) ?? throw new InvalidOperationException("Anchor missing.");
                var follower = com.Add(asm.GetComponentByName(names.Follower)) ?? throw new InvalidOperationException("Follower missing.");
                var a = OccurrencePlane(anchor, 0, com);
                var b = OccurrencePlane(follower, 0, com);
                using var hold = new ProductHoldOff(log, session.Pid, frame, 30);
                hold.Start();
                try
                {
                    app.CommandInProgress = true;
                    VerifyHold();
                    var feature = Mate(doc, a, b, swMateType_e.swMateCOINCIDENT, com);
                    bool rebuilt = doc.EditRebuild3();
                    int error = feature.GetErrorCode2(out bool warning);
                    VerifyHold();
                    log.Event("hold.mate", new { feature.Name, type = feature.GetTypeName2(), error, warning, rebuilt,
                        commandInProgress = app.CommandInProgress, overlay = hold.Hwnd, remaining = hold.Remaining.TotalSeconds,
                        keyboardAndMouse = hold.Details });
                    Require(rebuilt && error == 0 && !warning && feature.GetTypeName2() == "MateCoincident",
                        "Mate insertion under hold-off did not produce a healthy rebuilt mate.");
                }
                finally
                {
                    ReleaseHold(hold);
                }
                return true;

                void VerifyHold()
                {
                    OwnedFrame.RequireOverlay(session.Pid, frame, hold.Hwnd);
                    Require(app.CommandInProgress && hold.Remaining > TimeSpan.Zero && !hold.Ended.IsCompleted,
                        "The input hold or CommandInProgress ended before the mate call completed.");
                }
            }).WaitAsync(TimeSpan.FromSeconds(50));
        }
        finally
        {
            await Restore.Require(session, log, "CommandInProgress", "SolidWorks may keep its command state active.", app =>
            {
                RestoreCommandState(app, session.Pid, original);
            });
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void ReleaseHold(ProductHoldOff hold)
    {
        hold.Release("testComplete");
        var end = hold.Ended.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
        if (!end.Removed)
            throw new RestoreFailedException($"Hold-off removal was unverified: {end.RemoveError}");
    }

    private static void RestoreCommandState(ISldWorks app, int pid, bool expected)
    {
        Require(app.GetProcessID() == pid, "Wrong PID during command restoration.");
        app.CommandInProgress = expected;
        Require(app.CommandInProgress == expected, "CommandInProgress did not restore.");
    }

    public void CloseFixtures(ISldWorks app)
    {
        var snapshot = Snap.Of(app);
        if (snapshot.Pid != session.Pid || OwnDocuments.ForeignOrUnknown(snapshot) is not { Count: 0 })
            throw new InvalidOperationException("Cannot close fixture documents while foreign documents may be open.");
        foreach (var doc in snapshot.Documents.OrderByDescending(doc => doc.Type))
        {
            if (doc.Path.Length == 0 ? _untitled.Contains(doc.Title)
                : string.Equals(Path.GetDirectoryName(doc.Path), folder, StringComparison.OrdinalIgnoreCase))
                app.QuitDoc(doc.Title);
        }
    }
}
