#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class AgentAcceptanceFixture
{
    private sealed record U2Preparation(string DocumentRef, Dictionary<string, string> ChildSha256);

    private static JsonObject PopulateU2Assembly(ISldWorks app, HiddenDoc<ModelDoc2> hidden, string fixtureInstance,
        string path, string blankHash, string manifest, FrameInputHold hold, CancellationToken cancel)
    {
        var folder = RequireSaveSetFixturePath(fixtureInstance, path, assembly: true);
        if (!PathIdentity.Comparer.Equals(Path.GetFileName(path), "U2Drive.sldasm"))
            throw new IOException("Only the designated disposable U2 assembly can be populated.");
        var request = JsonSerializer.Deserialize<U2Preparation>(manifest, JsonSerializerOptions.Web);
        if (request is not { ChildSha256.Count: 3 } || U2AssemblyInputs.Any(leaf =>
            !request.ChildSha256.TryGetValue(leaf, out var digest) ||
            digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit)))
            throw new IOException("Supply the checked layout, pinion and wheel hashes.");
        using var output = OutputDirectory.Pin(folder, FileObjectIdentity.ReadDirectory(folder));
        using var document = AgentDocuments.Resolve(app, request.DocumentRef);
        if (document.Model is not AssemblyDoc || !document.State.Visible || document.State.Dirty ||
            !PathIdentity.Comparer.Equals(document.State.Path, path) ||
            !AgentDocuments.IsOriginatingDocument(document.State.DocumentRef) ||
            AgentDocuments.Inventory(app) is not [var sole] || sole != document.State)
            throw new IOException("Start with only the approved clean worker-owned saved blank assembly.");
        var model = document.Model;
        var blank = AgentAssemblySnapshot.Read(model, cancel);
        if (blank.Components.Length != 0 || blank.Mates.Length != 0)
            throw new IOException("The approved U2 assembly is not blank.");

        var children = request.ChildSha256.ToDictionary(entry => Path.Combine(folder, entry.Key),
            entry => CheckedFile(Path.Combine(folder, entry.Key), entry.Value), PathIdentity.Comparer);
        foreach (var item in children)
            _ = WritePreflight.ResolveDeclaredPath(item.Key, "U2 saved fixture input");
        var original = CheckedFile(path, blankHash);
        var leaf = Path.GetFileName(path);
        RequireHold();
        using var work = output.CreateChild("p-" + Guid.NewGuid().ToString("N")[..8]);
        using var blankBackup = Copy(leaf, "Blank.sldasm", original);
        var stages = new JsonArray();
        var receipt = new JsonObject
        {
            ["assembly"] = path,
            ["documentRef"] = document.State.DocumentRef,
            ["blankBackup"] = Path.Combine(work.Path, "Blank.sldasm"),
            ["blankBackupIdentity"] = JsonSerializer.SerializeToNode(blankBackup.State.Identity, JsonSerializerOptions.Web),
            ["blankSha256"] = blankBackup.State.Sha256,
            ["stages"] = stages,
        };
        var receiptPath = Path.Combine(work.Path, "preparation.json");
        receipt["receiptPath"] = receiptPath;
        using var ui = new UiDocumentScope();
        var opened = new List<UiDocument>();
        var ownedIdentity = ui.Identify(model);
        var stage = "open checked inputs";
        var saveAttempted = false;
        var saveReturned = false;
        var saveErrors = 0;
        var saveWarnings = 0;
        Record("verified blank and backup");
        try
        {
            foreach (var input in children)
            {
                RequireHold();
                AgentAssemblyCreate.OpenInput(app, new(input.Key, input.Value, null), ui, opened, _ => { });
            }
            ActivateAssembly();
            VerifyChildren();
            Record(stage);

            stage = "place fixture occurrences";
            var populated = PlaceU2Assembly(app, model, path, children.Keys, RequireActive, (label, error) =>
            {
                if (label == "placed fixture occurrences" && error is null)
                {
                    Record(stage);
                    stage = "apply axis, axial position and external gear mates";
                }
            }, cancel);
            Record(stage);

            stage = "save exact disposable assembly";
            VerifyChildren();
            _ = ReadCheckedBlankBackup();
            if (LivePartWritePreflight.ReadFile(path) != original)
                throw new IOException("The saved blank or its checked backup changed before native save.");
            Record("about to save the exact checked disposable assembly");
            RequireActive();
            saveAttempted = true;
            var savedNatively = model.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref saveErrors, ref saveWarnings);
            saveReturned = true;
            if (!savedNatively || saveErrors != 0 || saveWarnings != 0 || model.GetSaveFlag())
                throw new IOException($"SolidWorks did not cleanly save the populated fixture ({saveErrors}/{saveWarnings}).");
            var saved = LivePartWritePreflight.ReadFile(path);
            if (saved.Sha256 == original.Sha256)
                throw new IOException("The populated save did not publish different native bytes.");
            var after = AgentDocuments.Observe(app, model);
            if (after.DocumentRef != request.DocumentRef || !PathIdentity.Comparer.Equals(after.Path, path))
                throw new IOException("The populated save did not keep its exact owned live document.");
            receipt["assemblySha256"] = saved.Sha256;
            Record(stage);

            stage = "independently reopen identical native bytes";
            using var check = Copy(leaf, "Check.sldasm", saved);
            RequireHold();
            var persisted = hidden.With(Path.Combine(work.Path, "Check.sldasm"), candidate =>
                ReadPopulatedU2Assembly(candidate, children.Keys, app.RevisionNumber(), cancel), cancel, allowedOpenWarnings: 0);
            if (!populated.EquivalentCopy(persisted, 1e-7))
                throw new IOException("The persisted fixture differs from the live assembly: " + populated.DescribeCopyDifference(persisted, 1e-7));
            ActivateAssembly();
            _ = ReadCheckedBlankBackup();
            if (LivePartWritePreflight.ReadFile(path) != saved)
                throw new IOException("Independent reopening changed the saved source or its blank backup.");
            VerifyChildren();
            receipt["persistedOccurrences"] = JsonSerializer.SerializeToNode(persisted.Components, JsonSerializerOptions.Web);
            receipt["persistedMates"] = JsonSerializer.SerializeToNode(persisted.Mates, JsonSerializerOptions.Web);
            receipt["verified"] = true;
            Record(stage);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            receipt["verified"] = false;
            receipt["failedStage"] = stage;
            receipt["error"] = error.Message;
            receipt["saveAttempted"] = saveAttempted;
            receipt["saveReturned"] = saveReturned;
            receipt["saveErrors"] = saveErrors;
            receipt["saveWarnings"] = saveWarnings;
            receipt["disposition"] = "Live changes left for teardown of the isolated disposable cohort.";
            Record("fixture preparation failed");
            Audit("savedSource", () =>
            {
                output.RequireCurrent();
                var current = LivePartWritePreflight.ReadFile(path);
                return new { path, current, sameAsApprovedBlank = current == original };
            });
            Audit("checkedBlankBackup", ReadCheckedBlankBackup);
            Audit("liveAssembly", () =>
            {
                var live = AgentDocuments.Observe(app, model);
                if (live.DocumentRef != request.DocumentRef || !PathIdentity.Comparer.Equals(live.Path, path))
                    throw new IOException("The live document no longer has the approved fixture identity.");
                return live;
            });
        }
        return receipt;

        void ActivateAssembly()
        {
            RequireHold();
            int errors = 0;
            var activated = app.ActivateDoc3(document.State.Title, false,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref errors);
            try
            {
                if (activated is not ModelDoc2 active || ui.Identify(active) != ownedIdentity || errors != 0)
                    throw new IOException("Could not activate the exact owned fixture assembly.");
            }
            finally { ComObjects.Release(activated); }
        }

        void RequireActive()
        {
            RequireHold();
            if (ui.Active(app) != ownedIdentity || !opened.Append(ownedIdentity).ToHashSet().SetEquals(ui.Inventory(app)))
                throw new IOException("The active assembly or exact disposable document inventory changed.");
            RequireHold();
        }

        void RequireHold()
        {
            cancel.ThrowIfCancellationRequested();
            output.RequireCurrent();
            if (!hold.IsHolding)
                throw new IOException("SolidWorks input is no longer held for the exact assembly fixture.");
        }

        void VerifyChildren()
        {
            foreach (var input in children)
                if (LivePartWritePreflight.ReadFile(input.Key) != input.Value)
                    throw new IOException($"Checked fixture input '{input.Key}' changed.");
        }

        OutputFileState ReadCheckedBlankBackup()
        {
            work.RequireCurrent();
            var current = blankBackup.ReadCurrentState();
            if (current.Identity != blankBackup.State.Identity || current.Identity != work.Find("Blank.sldasm") ||
                current.Length != original.Length || current.Sha256 != original.Sha256)
                throw new IOException("The pinned blank backup is no longer the checked original.");
            return current;
        }

        void Audit<T>(string key, Func<T> inspect)
        {
            try { receipt[key] = JsonSerializer.SerializeToNode(inspect(), JsonSerializerOptions.Web); }
            catch (Exception error) when (error is IOException or InvalidOperationException or
                System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
            {
                receipt[key + "Error"] = error.Message;
            }
            Record("audited " + key);
        }

        void Record(string label)
        {
            stages.Add(label);
            work.RequireCurrent();
            AtomicFile.Write(receiptPath, JsonSerializer.SerializeToUtf8Bytes(receipt), flushToDisk: true);
        }

        OutputDirectory.OutputFile Copy(string from, string to, WriteFileState expected)
        {
            RequireHold();
            work.RequireCurrent();
            FileObjectIdentity created;
            using (var source = ClosedPartSnapshot.OpenForBackup(Path.Combine(folder, from)))
            {
                _ = FileObjectIdentity.ReadSingleStream(source.SafeFileHandle);
                using var copy = new FileStream(Path.Combine(work.Path, to), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                source.CopyTo(copy);
                copy.Flush(flushToDisk: true);
                created = FileObjectIdentity.ReadSingleStream(copy.SafeFileHandle);
            }
            var pin = work.OpenForBackup(to);
            if (pin.State.Identity == created && pin.State.Sha256 == expected.Sha256)
                return pin;
            pin.Dispose();
            throw new IOException("A fixture backup did not match the checked source bytes.");
        }

        static WriteFileState CheckedFile(string file, string digest)
        {
            var state = LivePartWritePreflight.ReadFile(file);
            if (!StringComparer.OrdinalIgnoreCase.Equals(digest, state.Sha256))
                throw new IOException($"The disposable fixture file '{file}' does not have its declared hash.");
            return state;
        }
    }

    internal static AgentAssemblySnapshot PlaceU2Assembly(ISldWorks app, ModelDoc2 model, string path,
        IEnumerable<string> children, Action requireAuthority, Action<string, Exception?> checkpoint, CancellationToken cancel,
        PopulationProgress? progress = null, bool includeGearMate = true)
    {
        if (model is not AssemblyDoc assembly)
            throw new IOException("The approved U2 fixture parent is not an assembly.");
        var folder = Path.GetDirectoryName(path)!;
        using var reads = new AssemblyReads();
        var extension = reads.Keep(model.Extension);
        // Pinned fixture placement, converted from millimetres to metres. The two
        // axis-coincident and point-distance pairs leave each gear free to rotate.
        var (layout, pinion, wheel) = RunObserved("placeOccurrences", "placed fixture occurrences", () =>
            (Insert(U2AssemblyInputs[0], 0, 0, 0),
             Insert(U2AssemblyInputs[1], 0, -.005, 0),
             Insert(U2AssemblyInputs[2], .060, -.005, Math.PI / 60)));

        _ = RunObserved("applyMates", "before top-only rebuild", () =>
        {
            Mate("pinionAxis", swMateType_e.swMateCOINCIDENT, Axis(pinion, "Gear Axis"), Axis(layout, "S1 Axis"));
            Mate("wheelAxis", swMateType_e.swMateCOINCIDENT, Axis(wheel, "Gear Axis"), Axis(layout, "S2 Axis"));
            var plane = FirstPlane(layout);
            Mate("pinionOffset", swMateType_e.swMateDISTANCE, Origin(pinion), Plane(layout, plane), .005, true);
            Mate("wheelOffset", swMateType_e.swMateDISTANCE, Origin(wheel), Plane(layout, plane), .005, true);
            if (includeGearMate)
                Mate("gearRatio", swMateType_e.swMateGEAR, Axis(pinion, "Gear Axis"), Axis(wheel, "Gear Axis"),
                    flip: U2GearMateEvidence.RequestedFlip, numerator: U2GearMateEvidence.RequestedNumerator,
                    denominator: U2GearMateEvidence.RequestedDenominator);
            Clear();
            return true;
        });
        _ = RunObserved("rebuildTopOnly", "after top-only rebuild", () =>
        {
            requireAuthority();
            return model.ForceRebuild3(true) ? true :
                throw new IOException("SolidWorks did not solve the fixture assembly.");
        });
        return ReadPopulatedU2Assembly(model, children, app.RevisionNumber(), cancel, progress, "afterTopOnlyRebuild", includeGearMate);

        T RunObserved<T>(string stage, string boundary, Func<T> mutate)
        {
            Exception? nativeError = null;
            try { return progress is null ? mutate() : progress.Run(stage, mutate); }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                nativeError = error;
                throw;
            }
            finally
            {
                if (!cancel.IsCancellationRequested && progress?.Fault is null)
                    checkpoint(boundary, nativeError);
            }
        }

        Component2 Insert(string name, double x, double z, double phase)
        {
            requireAuthority();
            var source = Path.Combine(folder, name);
            Component2? AddComponent() => reads.Keep(assembly.AddComponent5(source, 0, "", false, "", x, 0, z) as Component2);
            var occurrence = progress is null ? AddComponent() : progress.RunMutation($"insertOccurrence/{name}", requireAuthority, AddComponent);
            if (occurrence is null || !PathIdentity.Comparer.Equals(source, occurrence.GetPathName()))
                throw new IOException($"SolidWorks did not insert the checked '{name}'.");
            var utility = reads.Keep(app.GetMathUtility() as MathUtility);
            var c = Math.Cos(phase);
            var s = Math.Sin(phase);
            var transform = reads.Keep(utility?.CreateTransform(new double[] { c, s, 0, -s, c, 0, 0, 0, 1, x, 0, z, 1, 0, 0, 0 }) as MathTransform);
            if (transform is null)
                throw new IOException($"Could not create the verified placement frame for '{name}'.");
            requireAuthority();
            occurrence.Transform2 = transform;
            var fixedExpected = name == U2AssemblyInputs[0];
            if (occurrence.IsFixed() != fixedExpected)
            {
                Clear();
                requireAuthority();
                if (!occurrence.Select4(false, null, false))
                    throw new IOException($"Could not select the exact occurrence of '{name}'.");
                requireAuthority();
                if (fixedExpected)
                    assembly.FixComponent();
                else
                    assembly.UnfixComponent();
                Clear();
                if (occurrence.IsFixed() != fixedExpected)
                    throw new IOException($"The fixed state of '{name}' did not match the fixture recipe.");
            }
            return occurrence;
        }

        void Mate(string label, swMateType_e kind, (Component2 Component, string Name, string Type) first,
            (Component2 Component, string Name, string Type) second, double distance = 0, bool flip = false,
            double numerator = 1, double denominator = 1)
        {
            Clear();
            Select(first, false);
            Select(second, true);
            requireAuthority();
            const int alignment = (int)swMateAlign_e.swMateAlignCLOSEST;
            if (kind == swMateType_e.swMateGEAR)
                progress?.Record("gearMate/constructor", "arguments", JsonSerializer.SerializeToNode(new
                {
                    nativeType = (int)kind, alignment, flip, distance, distanceUpper = distance, distanceLower = distance,
                    numerator, denominator, numeratorBits = DoubleBits(numerator), denominatorBits = DoubleBits(denominator),
                    angle = 0.0, angleUpper = 0.0, angleLower = 0.0,
                    forPositioningOnly = false, lockRotation = false, widthMateOption = 0,
                    endpoints = new[] { first, second }.Select(endpoint => new
                    {
                        owner = endpoint.Component.Name2, configuration = endpoint.Component.ReferencedConfiguration,
                        selectionName = endpoint.Name, selectionType = endpoint.Type,
                    }).ToArray(),
                }, JsonSerializerOptions.Web)!.AsObject());

            void AddMate()
            {
                var mate = reads.Keep(assembly.AddMate5((int)kind, alignment, flip, distance, distance,
                    distance, numerator, denominator, 0, 0, 0, false, false, 0, out var status));
                if (mate is null || status != (int)swAddMateError_e.swAddMateError_NoError)
                    throw new IOException($"SolidWorks refused the fixture mate {kind} ({status}).");
            }

            if (progress is null)
                AddMate();
            else
                progress.RunMutation($"addMate/{label}", requireAuthority, AddMate);
        }

        void Select((Component2 Component, string Name, string Type) endpoint, bool append)
        {
            var feature = endpoint.Type == "EXTSKETCHPOINT" ? null : reads.Keep(endpoint.Component.FeatureByName(endpoint.Name) as Feature);
            requireAuthority();
            if (feature?.Select2(append, 1) == true)
                return;
            var stem = Path.GetFileNameWithoutExtension(path);
            var selection = $"{endpoint.Name}@{endpoint.Component.Name2}@{stem}";
            requireAuthority();
            if (!extension.SelectByID2(selection, endpoint.Type, 0, 0, 0, append, 1, null, 0))
                throw new IOException($"Could not select exact fixture entity '{selection}'.");
        }

        string FirstPlane(Component2 component)
        {
            if (reads.Keep(component.GetModelDoc2() as ModelDoc2) is not { } nativePart)
                throw new IOException("The exact layout occurrence has no resolved part.");
            for (var feature = reads.Keep(nativePart.FirstFeature() as Feature); feature is not null;
                feature = reads.Keep(feature.GetNextFeature() as Feature))
                if (feature.GetTypeName2() == "RefPlane")
                    return feature.Name;
            throw new IOException("The exact layout occurrence has no reference plane.");
        }

        static (Component2, string, string) Axis(Component2 component, string name) => (component, name, "AXIS");
        static (Component2, string, string) Plane(Component2 component, string name) => (component, name, "PLANE");
        static (Component2, string, string) Origin(Component2 component) => (component, "Point1@Origin", "EXTSKETCHPOINT");

        void Clear()
        {
            requireAuthority();
            model.ClearSelection2(true);
        }

    }

    internal static AgentAssemblySnapshot ReadPopulatedU2Assembly(ModelDoc2 candidate,
        IEnumerable<string> children, string revision, CancellationToken cancel, PopulationProgress? progress = null,
        string? phase = null, bool includeGearMate = true, bool requireCleanParts = true)
    {
        var state = AgentAssemblySnapshot.Read(candidate, cancel, progress: progress, gearReadPhase: phase);
        var expectedPaths = children.ToHashSet(PathIdentity.Comparer);
        if (state.Components.Length != 3 ||
            !expectedPaths.SetEquals(state.Components.Select(item => item.Path)) ||
            state.Components.Any(item => item.Virtual || (requireCleanParts && item.DocumentDirty != false) ||
                item.Fixed != PathIdentity.Comparer.Equals(Path.GetFileName(item.Path), U2AssemblyInputs[0])) ||
            state.Mates.Length != (includeGearMate ? 5 : 4) || state.Mates.Any(item => item.Suppressed || item.Error != 0 || item.Warning))
            throw new IOException("The assembly did not contain the exact resolved three occurrences and expected healthy mates.");
        var gearMates = state.Mates.Where(item => item.NativeType == (int)swMateType_e.swMateGEAR).ToArray();
        if (!includeGearMate && gearMates.Length == 0)
            return state;
        if (!includeGearMate || gearMates is not [{ Definition: { } definition } mate])
            throw new IOException("The assembly did not contain the expected gear mate inventory.");
        using var gear = JsonDocument.Parse(definition);
        var numerator = gear.RootElement.GetProperty("GearRatioNumerator").GetDouble();
        var denominator = gear.RootElement.GetProperty("GearRatioDenominator").GetDouble();
        var reverse = gear.RootElement.GetProperty("Reverse").GetBoolean();
        var observation = U2GearMateEvidence.ForRevision(revision);
        if (!U2GearMateEvidence.MatchesObservedRatio(observation, numerator, denominator, reverse))
            throw new IOException($"The native gear mate's stored ratio and Reverse differ from the fixture expectation for {revision}.");
        if (observation is not null)
        {
            using var reads = new AssemblyReads();
            var extension = reads.Keep(candidate.Extension);
            if (AgentAssemblySnapshot.Resolve(extension, mate.Identity, reads) is not Feature feature ||
                !AgentAssemblySnapshot.SameIdentity(extension, mate.Identity, AgentAssemblySnapshot.Token(extension, feature)) ||
                reads.Keep(feature.GetSpecificFeature2()) is not Mate2 native || native.GetMateEntityCount() != 2 ||
                !U2GearMateEvidence.MatchesObservedEndpoints(observation, state, mate, expectedPaths,
                    SignAlongFixtureAxis(GearDirection(native, 0, reads)), SignAlongFixtureAxis(GearDirection(native, 1, reads))))
                throw new IOException("The native gear mate did not bind the observed pinion-to-wheel axes, configurations and directions.");
        }
        return state;
    }

    internal static void JournalGearMate(PopulationProgress progress, string? phase, string configuration, string name,
        GearMateFeatureData gear, Mate2 mate, AssemblyMateEndpoint[] endpoints,
        IReadOnlyList<AssemblyOccurrence> components, AssemblyReads reads)
    {
        var numerator = gear.GearRatioNumerator;
        var denominator = gear.GearRatioDenominator;
        var reverse = gear.Reverse;
        var owners = endpoints.Select(endpoint =>
            components.SingleOrDefault(component => component.Name == endpoint.Component)).ToArray();
        progress.Record($"gearMate/{phase}", "readback", JsonSerializer.SerializeToNode(new
        {
            name, nativeType = mate.Type, alignment = mate.Alignment, configuration, reverse,
            numerator = ObservedValue(numerator), denominator = ObservedValue(denominator),
            numeratorBits = DoubleBits(numerator), denominatorBits = DoubleBits(denominator),
            endpoints = endpoints.Select((endpoint, index) => new
            {
                endpoint.Component, endpoint.Type, endpoint.PortableEntity,
                identity = owners[index]?.Identity, configuration = owners[index]?.Configuration,
                path = owners[index]?.Path,
            }).ToArray(),
        }, JsonSerializerOptions.Web)!.AsObject());

        if (endpoints.Length != 2 || !owners.Select(owner => Path.GetFileName(owner?.Path) ?? "")
            .ToHashSet(PathIdentity.Comparer).SetEquals(["P.sldprt", "W.sldprt"]))
            return;

        try
        {
            var directions = new[] { GearDirection(mate, 0, reads), GearDirection(mate, 1, reads) };
            var signs = directions.Select(SignAlongFixtureAxis).ToArray();
            // This pinned external pair has two planned +Z axes. Rule H compares Reverse
            // with the requested sense corrected by the signs of both native directions.
            bool? externalSenseMatches = signs.Contains(0) ? null : reverse == (signs[0] != signs[1]);
            progress.Record($"gearMate/{phase}", "directions", JsonSerializer.SerializeToNode(new
            {
                expectedDirections = new[] { new double[] { 0, 0, 1 }, new double[] { 0, 0, 1 } },
                nativeDirections = directions.Select(direction => direction?.Select(ObservedValue).ToArray()).ToArray(),
                nativeDirectionBits = directions.Select(direction => direction?.Select(DoubleBits).ToArray()).ToArray(),
                signs, externalSenseMatches,
            }, JsonSerializerOptions.Web)!.AsObject());
        }
        catch (System.Runtime.InteropServices.COMException error)
        {
            progress.Record($"gearMate/{phase}", "directionsUnavailable", new JsonObject { ["error"] = error.Message });
        }

    }

    private static double[]? GearDirection(Mate2 mate, int index, AssemblyReads reads) =>
        reads.Keep(mate.MateEntity(index))?.EntityParams is double[] { Length: >= 6 } values ? values[3..6] : null;

    private static int SignAlongFixtureAxis(double[]? direction)
    {
        if (direction is null || direction.Any(value => !double.IsFinite(value)))
            return 0;
        var length = Math.Sqrt(direction.Sum(value => value * value));
        if (!double.IsFinite(length) || length < 1e-12)
            return 0;
        var along = direction[2] / length;
        return Math.Abs(along) >= .99 ? Math.Sign(along) : 0;
    }

    private static object ObservedValue(double value) =>
        double.IsFinite(value) ? value : value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string DoubleBits(double value) =>
        BitConverter.DoubleToInt64Bits(value).ToString("X16", System.Globalization.CultureInfo.InvariantCulture);
}
#endif
