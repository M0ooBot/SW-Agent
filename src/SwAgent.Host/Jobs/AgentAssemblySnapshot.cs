using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Host.Verification;
using SwAgent.Internal;
using SwAgent.Host.Journal;
using SwAgent.Core.Timing;
using System.Runtime.InteropServices;

namespace SwAgent.Host.Jobs;

internal sealed record AssemblyOccurrence(string Identity, string Name, string Path, string Configuration,
    int Suppression, bool Fixed, bool Virtual, double[]? Transform, bool? DocumentDirty);
/// <summary>Where one component is and whether its part has unsaved changes.</summary>
internal sealed record AssemblyPlacement(string Name, double[]? Transform, bool? DocumentDirty);
internal sealed record AssemblyMate(string Identity, string Name, string Type, bool Suppressed, int Error, bool Warning,
    double[] Dimensions, AssemblyMateEndpoint[] Endpoints, int? NativeType = null, int? Alignment = null,
    bool? Flipped = null, bool? RotationLocked = null, int? FirstArcCondition = null, int? SecondArcCondition = null,
    string? Definition = null);
internal sealed record AssemblyMateEndpoint(string Component, string Entity, int Type = 0, string? PortableEntity = null);
internal sealed record AssemblyEquation(string Text, bool Global, double? Value, bool Disabled = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool EvaluationFailed = false);
internal sealed record AssemblyEquationSettings(bool AutomaticRebuild, bool AutomaticSolveOrder, int AngularUnits, string FilePath, bool LinkToFile, int DisabledCount = 0);
internal sealed record AssemblyFeature(string Parent, string Name, string Type, bool Suppressed, int Error, bool Warning, double[] Dimensions, string? StructuralDefinition = null);
internal sealed record AssemblyFeatureDifference(AssemblyFeature[] Before, AssemblyFeature[] After);
internal sealed record AssemblyStateChange<T>(T Before, T After);
internal sealed record AssemblyObjectSet(AssemblyOccurrence[] Components, AssemblyMate[] Mates);
internal sealed record AssemblyDifference(AssemblyObjectSet Created, AssemblyObjectSet Removed,
    AssemblyStateChange<AssemblyOccurrence>[] ChangedComponents, AssemblyStateChange<AssemblyMate>[] ChangedMates,
    AssemblyStateChange<AssemblyOccurrence>[] Moved, bool EquationsChanged, AssemblyFeatureDifference? FeaturesChanged = null, bool ConfigurationsChanged = false)
{
    internal bool IsEmpty => Created.Components.Length == 0 && Created.Mates.Length == 0 &&
        Removed.Components.Length == 0 && Removed.Mates.Length == 0 && ChangedComponents.Length == 0 &&
        ChangedMates.Length == 0 && Moved.Length == 0 && !EquationsChanged && FeaturesChanged is null && !ConfigurationsChanged;
}

// A strict snapshot can fail after reading usable object witnesses. Save those witnesses for cleanup.
internal sealed class AssemblyObjectObservations
{
    internal List<AssemblyOccurrence> Components { get; } = [];
    internal List<AssemblyMate> Mates { get; } = [];

    internal AssemblyObjectSet CreatedSince(ModelDoc2 model, AgentAssemblySnapshot baseline, double tolerance,
        Action<Exception> report)
    {
        AssemblyOccurrence[] components = [];
        AssemblyMate[] mates = [];
#pragma warning disable CA1031 // A failure rebinding one kind of object does not disqualify the other kind's evidence.
        if (Components.Count != 0)
        {
            var prior = baseline with { Mates = [] };
            try { components = prior.Compare(model, prior with { Components = [.. Components] }, tolerance).Created.Components; }
            catch (Exception failure) { report(failure); }
        }
        if (Mates.Count != 0)
        {
            var prior = baseline with { Components = [] };
            try { mates = prior.Compare(model, prior with { Mates = [.. Mates] }, tolerance).Created.Mates; }
            catch (Exception failure) { report(failure); }
        }
#pragma warning restore CA1031
        return new(components, mates);
    }
}

/// <summary>A mate end SolidWorks returned no geometry for; the ends of a suppressed component's mates are such.</summary>
/// <param name="mate">The mate's name.</param>
/// <param name="component">The component the end belongs to, when SolidWorks names one.</param>
internal sealed class UnresolvedMateEndpointException(string mate, string? component)
    : IOException($"Mate '{mate}' returned an unresolved endpoint.")
{
    internal string? Component { get; } = component;
}

internal sealed record AgentAssemblySnapshot(string Configuration, AssemblyOccurrence[] Components, AssemblyMate[] Mates,
    AssemblyEquation[] Equations, AssemblyFeature[]? Features = null, AssemblyEquationSettings? EquationSettings = null,
    string[]? Configurations = null, ReadModelContent.ReadProperty[]? Properties = null)
{
    internal const double DefaultTolerance = 1e-9;

#if DEBUG
    /// <summary>Debug only, for the comparison job: how often a mate end on this thread had to be found among its part's faces.</summary>
    [ThreadStatic] internal static int FaceListSearches;

    /// <summary>Debug only, for the comparison job: a face end skips the direct translation to its part, so it is searched for
    /// among the part's faces. No live fixture has made SolidWorks refuse a translation.</summary>
    [ThreadStatic] internal static bool SearchFaceLists;
#endif

    internal bool HasLightweightOccurrences() => Components.Any(component =>
        (swComponentSuppressionState_e)component.Suppression is
            swComponentSuppressionState_e.swComponentLightweight or swComponentSuppressionState_e.swComponentFullyLightweight);

    /// <summary>Only the placements and save flags of the components, for a few calls each instead of a full read.</summary>
    internal static AssemblyPlacement[] ReadPlacements(ModelDoc2 model, CancellationToken cancel)
    {
        using var flag = JobCommandScope.Reads();
        using var reads = new AssemblyReads();
        var raw = ReadNativeArray(((AssemblyDoc)model).GetComponents(false), "assembly occurrences");
        reads.KeepAll(raw);
        return [.. raw.Select(item =>
        {
            cancel.ThrowIfCancellationRequested();
            if (item is not Component2 component)
                throw new IOException("The assembly returned an unreadable occurrence.");
            var child = reads.Keep(component.GetModelDoc2()) as ModelDoc2;
            return new AssemblyPlacement(component.Name2, reads.Keep(component.Transform2)?.ArrayData as double[], child?.GetSaveFlag());
        })];
    }

    internal static AgentAssemblySnapshot Read(ModelDoc2 model, CancellationToken cancel, AssemblyObjectObservations? observations = null)
    {
        using var phase = JobMeasurements.PhaseUnlessInPhase("assemblyRead");
        using var flag = JobCommandScope.Reads();
        if (model is not AssemblyDoc assembly)
            throw new IOException("The approved model is not an assembly.");
        using var reads = new AssemblyReads();
        var config = reads.Keep(model.GetActiveConfiguration() as Configuration)
            ?? throw new IOException("The active assembly configuration is unreadable.");
        var extension = reads.Keep(model.Extension);
        var raw = ReadNativeArray(assembly.GetComponents(false), "assembly occurrences");
        reads.KeepAll(raw);
        if (raw.Length > 65_536 || assembly.GetComponentCount(false) != raw.Length)
            throw new IOException("SolidWorks returned an incomplete occurrence inventory.");
        var components = observations?.Components ?? new List<AssemblyOccurrence>(raw.Length);
        foreach (var item in raw)
        {
            cancel.ThrowIfCancellationRequested();
            if (item is not Component2 component)
                throw new IOException("The assembly returned an unreadable occurrence.");
            int suppression = component.GetSuppression2();
            if (suppression is < 0 or > 4)
                throw new IOException($"The suppression state for '{component.Name2}' is unsupported ({suppression}).");
            var transform = reads.Keep(component.Transform2)?.ArrayData;
            var frame = transform as double[];
            if (transform is not null && frame is not { Length: 16 } || frame?.Any(value => !double.IsFinite(value)) == true ||
                frame is null && suppression is 2 or 3)
                throw new IOException($"The occurrence transform for '{component.Name2}' is incomplete.");
            var childObject = reads.Keep(component.GetModelDoc2());
            var child = childObject as ModelDoc2;
            var path = component.GetPathName() ?? "";
            var isVirtual = component.IsVirtual;
            if (childObject is not null and not ModelDoc2 || child is not null &&
                (child is not PartDoc || !isVirtual && !PathIdentity.Comparer.Equals(child.GetPathName(), path)))
                throw new IOException($"Occurrence '{component.Name2}' does not bind its recorded native part.");
            components.Add(new(Token(extension, component), component.Name2, path,
                component.ReferencedConfiguration, suppression, component.IsFixed(), isVirtual,
                frame, child?.GetSaveFlag()));
        }

        var mates = observations?.Mates ?? new List<AssemblyMate>();
        var features = new List<AssemblyFeature>();
        var budget = 65_536;
        // Disposed with the read, before the objects it holds are released: nothing is carried to another read.
        using var sources = CheaperReads.Uses(CheaperRead.MateTable) ? new MateSources(reads, () => GuardWalk(0)) : null;
        var mateGroups = 0;
        bool? notesEmpty = null;
        int lightCount = model.GetLightSourceCount();
        if (lightCount is < 0 or > 128)
            throw new IOException("The native assembly light inventory exceeds the verified bounds.");
        var lightIds = new HashSet<int>();
        for (var feature = NativeFeature(model.FirstFeature()); feature is not null;
             feature = NativeFeature(feature.GetNextFeature()))
        {
            cancel.ThrowIfCancellationRequested();
            if (feature.GetTypeName2() == "MateGroup")
            {
                if (++mateGroups != 1) throw new IOException("The native assembly returned multiple mate groups.");
                ReadMateGroup(feature, 0);
            }
            else if (feature.GetTypeName2() != "Reference")
                ReadFeature(feature, "", "", 0);
        }
        if (lightIds.Count != lightCount)
            throw new IOException("The native assembly light inventory is incomplete.");

        var manager = reads.Keep(model.GetEquationMgr()) ?? throw new IOException("The assembly equation manager is unavailable.");
        var (equations, equationSettings) = ReadEquations(manager, cancel);

        string[] configurations = ComObjects.AsStrings(model.GetConfigurationNames()).Order(StringComparer.Ordinal).ToArray();
        if (configurations.Length != model.GetConfigurationCount() || !configurations.Contains(config.Name, StringComparer.Ordinal))
            throw new IOException("The native configuration inventory is incomplete.");
        RequireUniqueNames(configurations, "configuration");
        RequireUniqueNames(components.Select(component => component.Name), "component");
        RequireUniqueNames(mates.Select(mate => mate.Name), "mate");
        var snapshot = new AgentAssemblySnapshot(config.Name, components.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray(),
            mates.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray(), equations, features.ToArray(),
            equationSettings,
            configurations, ReadModelContent.ReadProperties(model, config.Name, cancel));
        return snapshot;

        void ReadMateGroup(Feature group, int depth)
        {
            GuardWalk(depth);
            for (var feature = NativeFeature(group.GetFirstSubFeature()); feature is not null;
                 feature = NativeFeature(feature.GetNextSubFeature()))
            {
                GuardWalk(depth);
                var type = feature.GetTypeName2();
                if (type == "FtrFolder")
                {
                    ReadMateGroup(feature, depth + 1);
                    continue;
                }
                if (!type.StartsWith("Mate", StringComparison.Ordinal) ||
                    reads.Keep(feature.GetSpecificFeature2() as Mate2) is not { } mate)
                    throw new IOException($"Mate group child '{feature.Name}' has no supported native definition ({type}).");
                var count = mate.GetMateEntityCount();
                if (count is < 1 or > 32)
                    throw new IOException($"Mate '{feature.Name}' did not return a complete endpoint count.");
                var endpoints = new AssemblyMateEndpoint[count];
                for (var index = 0; index < count; index++)
                {
                    var entity = reads.Keep(mate.MateEntity(index)) ??
                        throw new IOException($"Mate '{feature.Name}' returned an unreadable endpoint.");
                    var owner = reads.Keep(entity.ReferenceComponent);
                    if (owner is not null && ReferenceEquals(reads.Keep(owner.GetModelDoc2()), model))
                        owner = null;
                    var reference = reads.Keep(entity.Reference) ??
                        throw new UnresolvedMateEndpointException(feature.Name, owner?.Name2);
                    var endpointType = entity.ReferenceType2;
                    if (endpointType <= 0) throw new IOException($"Mate '{feature.Name}' has an unknown endpoint type.");
                    string portable = PortableReference(owner, reference, endpointType);
                    endpoints[index] = new(owner?.Name2 ?? "", Token(extension, reference), endpointType, portable);
                }
                var error = feature.GetErrorCode2(out var warning);
                int nativeType = mate.Type;
                bool distance = nativeType == (int)swMateType_e.swMateDISTANCE;
                bool angle = nativeType == (int)swMateType_e.swMateANGLE;
                object? definition = reads.Keep(feature.GetDefinition());
                int alignment = mate.Alignment;
                var definitionWitness = MateDefinition(nativeType, type, definition, mate, alignment, endpoints);
                mates.Add(new(Token(extension, feature), feature.Name, type, feature.IsSuppressed(), error, warning,
                    Dimensions(feature), endpoints, nativeType, alignment,
                    (distance || angle) && mate.CanBeFlipped ? mate.Flipped : null,
                    (definition as ConcentricMateFeatureData)?.LockRotation,
                    distance ? mate.DistanceFirstArcCondition : null, distance ? mate.DistanceSecondArcCondition : null, definitionWitness));
            }
        }

        string PortableReference(Component2? owner, object reference, int endpointType)
        {
            if (reference is RefPlane || reference is Feature planeFeature && planeFeature.GetTypeName2() == "RefPlane")
                return PortablePlane(owner, reference);
            if (owner is null)
                throw new IOException($"The assembly-context mate endpoint has no verified portable reference (native type {endpointType}).");
            var child = ResolveMateSource(owner);
            var known = sources?.Of(child);
            var childExtension = known?.Extension ?? reads.Keep(child.Extension);
            bool topology = reference is Face2 or Edge or Vertex;
            var underlying = reads.Keep(topology ? childExtension.GetCorrespondingEntity2(reference) : childExtension.GetCorresponding2(reference));
            var endpointToken = Token(extension, reference);
            var nativeToken = TryToken(childExtension, underlying ?? reference);
            string? originFailure = null;
            var direct = nativeToken.Length != 0;
#if DEBUG
            direct &= !(SearchFaceLists && reference is Face2);
#endif
            if (direct && Resolve(childExtension, nativeToken, reads) is { } native)
            {
                if (MatchesOccurrence(native))
                    return "component-entity:" + nativeToken;
            }
            if (endpointType == (int)swSelectType_e.swSelEXTSKETCHPOINTS && child is PartDoc)
            {
                var occurrenceToken = Token(extension, owner);
                var occurrenceName = owner.Name2;
                if (components.Count(component => component.Name == occurrenceName &&
                    SameIdentity(extension, component.Identity, occurrenceToken)) != 1 ||
                    !owner.IsVirtual && !PathIdentity.Comparer.Equals(child.GetPathName(), owner.GetPathName()))
                    throw new IOException("A mate sketch point does not bind a verified part occurrence.");
                if (TryComponentOrigin(owner, child, childExtension, extension, reference, endpointToken, reads,
                    () => GuardWalk(0), out originFailure, known) is { } originToken)
                    return "component-origin:" + originToken;
            }
            if (reference is Face2 && child is PartDoc part)
            {
                // Some IMateEntity2 faces do not translate in the assembly-to-part direction.
                // Enumerate source topology and accept only a unique exact native roundtrip.
                string? sourceToken = null;
#if DEBUG
                FaceListSearches++;
#endif
                // Every face is tried against this occurrence for every mate end; the table only spares listing them again.
                foreach (var face in known is null ? SourceFaces(part, () => GuardWalk(0)) : known.Faces(part, item => SourceFaces(item, static () => { })))
                {
                    GuardWalk(0);
                    if (!MatchesOccurrence(face)) continue;
                    if (sourceToken is not null)
                        throw new IOException("A mate endpoint maps to multiple source faces.");
                    sourceToken = known is null ? Token(childExtension, face) : known.FaceToken(face);
                }
                if (sourceToken is not null) return "component-entity:" + sourceToken;
            }
            throw new IOException($"Mate endpoint for '{owner.Name2}' could not be mapped to its source document (native type {endpointType}, " +
                $"raw {(reference is Face2 ? "face" : reference is SketchPoint ? "sketch point" : (reference as Feature)?.GetTypeName2() ?? "other")}, source mapping {underlying is not null}, " +
                $"source token {nativeToken.Length != 0})." + (originFailure is null ? "" : " " + originFailure));

            bool MatchesOccurrence(object candidate)
            {
                var occurrence = reads.Keep(topology ? owner.GetCorrespondingEntity(candidate) : owner.GetCorresponding(candidate));
                var occurrenceToken = occurrence is null ? "" : TryToken(extension, occurrence);
                return ReferenceEquals(reference, occurrence) || occurrenceToken.Length != 0 && SameIdentity(extension, endpointToken, occurrenceToken);
            }
        }

        IEnumerable<Face2> SourceFaces(PartDoc part, Action guardBody)
        {
            var bodies = ReadNativeArray(part.GetBodies2((int)swBodyType_e.swAllBodies, false), "mate endpoint source bodies");
            reads.KeepAll(bodies);
            foreach (var bodyObject in bodies)
            {
                guardBody();
                if (bodyObject is not Body2 body) throw new IOException("A mate endpoint source body is unreadable.");
                var faces = ReadNativeArray(body.GetFaces(), "mate endpoint source faces");
                reads.KeepAll(faces);
                if (body.GetFaceCount() != faces.Length)
                    throw new IOException("A mate endpoint source face inventory is incomplete.");
                foreach (var faceObject in faces)
                    yield return faceObject as Face2 ?? throw new IOException("A mate endpoint source face is unreadable.");
            }
        }

        string PortablePlane(Component2? owner, object reference)
        {
            var source = owner is null ? model : ResolveMateSource(owner);
            var known = sources?.Of(source, owner is null ? extension : null);
            var sourceExtension = known?.Extension ?? (owner is null ? extension : reads.Keep(source.Extension));
            var endpoint = TryToken(extension, reference);
            string? result = null;
            if (known is not null)
            {
                // Every plane of the source is still mapped into this occurrence and tested, so two that map still refuse.
                foreach (var plane in known.Planes())
                {
                    GuardWalk(0);
                    var sameKind = reference is RefPlane ? plane.Specific : plane.Feature;
                    if (sameKind is null) continue;
                    var mapped = owner is null ? sameKind : reads.Keep(owner.GetCorresponding(sameKind));
                    if (!Matches(mapped)) continue;
                    if (result is not null) throw new IOException("A mate datum plane maps to multiple source features.");
                    result = owner is null ? "assembly-plane:" + plane.Name : "component-plane:" + plane.Token;
                }
            }
            else for (var feature = NativeFeature(source.FirstFeature()); feature is not null;
                 feature = NativeFeature(feature.GetNextFeature()))
            {
                GuardWalk(0);
                if (feature.GetTypeName2() != "RefPlane") continue;
                var specific = reads.Keep(feature.GetSpecificFeature2());
                var sameKind = reference is RefPlane ? specific : feature;
                if (sameKind is null) continue;
                var mapped = owner is null ? sameKind : reads.Keep(owner.GetCorresponding(sameKind));
                if (!Matches(mapped)) continue;
                if (result is not null) throw new IOException("A mate datum plane maps to multiple source features.");
                result = owner is null ? "assembly-plane:" + feature.Name : "component-plane:" + Token(sourceExtension, feature);
            }
            return result ?? throw new IOException($"A mate datum plane could not be tied to a native plane in '{owner?.Name2 ?? model.GetTitle()}'.");

            bool Matches(object? candidate)
            {
                if (candidate is null) return false;
                if (ReferenceEquals(reference, candidate)) return true;
                var mappedToken = TryToken(extension, candidate);
                return endpoint.Length != 0 && mappedToken.Length != 0 && SameIdentity(extension, endpoint, mappedToken);
            }
        }

        ModelDoc2 ResolveMateSource(Component2 owner)
        {
            var child = reads.Keep(owner.GetModelDoc2() as ModelDoc2)
                ?? throw new IOException($"The endpoint document for '{owner.Name2}' is unresolved.");
            var active = sources is null ? reads.Keep(child.GetActiveConfiguration() as Configuration)?.Name
                : sources.Of(child).ActiveConfiguration;
            if (active != owner.ReferencedConfiguration)
                throw new IOException($"The source configuration for mate endpoint '{owner.Name2}' is not active.");
            return child;
        }

        void ReadFeature(Feature feature, string parent, string parentType, int depth)
        {
            GuardWalk(depth);
            var name = feature.Name;
            if (string.IsNullOrEmpty(name))
                throw new IOException("The assembly contained an unnamed feature.");
            var type = feature.GetTypeName2();
            var error = feature.GetErrorCode2(out var warning);
            string? definition = null;
            if (type is "ProfileFeature" or "3DProfileFeature")
            {
                var sketch = new List<string>();
                LivePartStructure.ReadSketch(feature, type == "3DProfileFeature", sketch, cancel);
                definition = JsonSerializer.Serialize(LivePartStructure.Unsigned([.. sketch]));
            }
            else if (type == "RefPlane")
            {
                if (reads.Keep(feature.GetSpecificFeature2() as RefPlane) is not { } plane ||
                    reads.Keep(plane.Transform)?.ArrayData is not double[] { Length: 16 } geometry ||
                    geometry.Any(value => !double.IsFinite(value)))
                    throw new IOException($"Plane '{name}' has an unreadable transform.");
                definition = JsonSerializer.Serialize(geometry.Select(LivePartStructure.Unsigned));
            }
            else if (type == "NotesAreaFtrFolder" && parentType == "DetailCabinet")
            {
                notesEmpty ??= ReadEmptyNotes();
                if (notesEmpty == true && reads.Keep(feature.GetFirstSubFeature()) is null &&
                    reads.Keep(feature.GetParents()) is null or object[] { Length: 0 } &&
                    reads.Keep(feature.GetChildren()) is null or object[] { Length: 0 })
                    definition = "native-empty-notes-marker";
            }
            else if (type is "AmbientLight" or "DirectionLight" && parentType == "EnvFolder")
            {
                if (reads.Keep(feature.GetSpecificFeature2()) is not Light light)
                    throw new IOException($"The native light '{name}' could not be bound to its feature.");
                int id = light.GetID();
                if (id < 0 || id >= lightCount || !lightIds.Add(id) ||
                    model.LightSourcePropertyValues[id] is not double[] { Length: 19 } properties ||
                    properties.Any(value => !double.IsFinite(value)))
                    throw new IOException($"The native light '{name}' has incomplete properties.");
                definition = JsonSerializer.Serialize(new
                {
                    nativeName = model.GetLightSourceName(id), userName = model.LightSourceUserName[id],
                    properties = properties.Select(LivePartStructure.Unsigned),
                    locked = model.IsLightLockedToModel(id), enabledInRender = extension.GetLightEnabledInRender(id),
                    keepInRenderScene = extension.GetKeepLightInRenderScene(id),
                });
            }
            features.Add(new(parent, name, type, feature.IsSuppressed(), error, warning, Dimensions(feature), definition));
            for (var child = NativeFeature(feature.GetFirstSubFeature()); child is not null;
                 child = NativeFeature(child.GetNextSubFeature()))
                ReadFeature(child, parent + "/" + name, type, depth + 1);
        }

        bool ReadEmptyNotes()
        {
            int count = extension.GetAnnotationCount();
            if (count is < 0 or > 16_384)
                throw new IOException("The native assembly annotation inventory exceeds the verified bounds.");
            var annotations = ReadNativeArray(extension.GetAnnotations(), "assembly annotations");
            if (annotations.Length != count)
                throw new IOException("The native assembly annotation inventory is incomplete.");
            reads.KeepAll(annotations);
            foreach (var item in annotations)
            {
                GuardWalk(0);
                if (item is not Annotation annotation)
                    throw new IOException("The native assembly returned an unreadable annotation.");
                if (annotation.GetType() == (int)swAnnotationType_e.swNote) return false;
            }
            return true;
        }

        double[] Dimensions(Feature feature)
        {
            var dimensions = new List<double>();
            for (var display = reads.Keep(feature.GetFirstDisplayDimension() as DisplayDimension); display is not null;
                 display = reads.Keep(feature.GetNextDisplayDimension(display) as DisplayDimension))
            {
                GuardWalk(0);
                var dimension = reads.Keep(display.GetDimension2(0));
                if (dimension is null || !double.IsFinite(dimension.SystemValue))
                    throw new IOException($"A dimension on '{feature.Name}' is unreadable.");
                dimensions.Add(LivePartStructure.Unsigned(dimension.SystemValue));
            }
            return dimensions.ToArray();
        }

        Feature? NativeFeature(object? raw) => reads.Keep(raw) switch
        {
            null => null,
            Feature feature => feature,
            _ => throw new IOException("A native assembly feature graph entry was unreadable."),
        };

        void GuardWalk(int depth)
        {
            cancel.ThrowIfCancellationRequested();
            if (depth > 32 || --budget <= 0)
                throw new IOException("The assembly feature graph exceeds the verified inspection bounds.");
        }
    }

    private static readonly HashSet<string> SupportedOrdinaryFeatures = new(StringComparer.Ordinal)
    {
        "CommentsFolder", "FavoriteFolder", "HistoryFolder", "SelectionSetFolder", "SensorFolder", "DocsFolder",
        "DetailCabinet", "EnvFolder", "InkMarkupFolder", "EqnFolder", "LiveSectionFolder",
        "RefPlane", "OriginProfileFeature", "ProfileFeature", "3DProfileFeature",
    };

    internal static (AssemblyEquation[] Equations, AssemblyEquationSettings Settings) ReadEquations(EquationMgr manager,
        CancellationToken cancel)
    {
        int equationCount = manager.GetCount();
        if (equationCount is < 0 or > 16_384)
            throw new IOException("The active equation table size is unsupported.");

        int disabledCount = manager.GetDisabledEquationCount();
        if (disabledCount != 0)
            throw new IOException("The inactive equation rows cannot be fully verified on this route.");
        // Disabling removes the equation from the active relations table. SolidWorks 2024 SP5
        // can return true from Disabled[index] for active rows even with zero disabled equations.
        var equations = new AssemblyEquation[equationCount];
        for (var index = 0; index < equations.Length; index++)
        {
            cancel.ThrowIfCancellationRequested();
            var text = manager.Equation[index];
            var global = manager.GlobalVariable[index];
            var value = manager.Value[index];
            var failed = manager.Status != index;
            equations[index] = new(text, global, double.IsFinite(value) ? value : null, EvaluationFailed: failed);
        }

        if (manager.GetCount() != equationCount || manager.GetDisabledEquationCount() != disabledCount)
            throw new IOException("The equation inventory changed while it was being read.");
        var settings = new AssemblyEquationSettings(manager.AutomaticRebuild, manager.AutomaticSolveOrder,
            manager.AngularEquationUnits, manager.FilePath, manager.LinkToFile, disabledCount);
        return (equations, settings);
    }

    internal static bool IsSupportedOrdinaryFeature(AssemblyFeature feature) => SupportedOrdinaryFeatures.Contains(feature.Type) ||
        feature.Type is "NotesAreaFtrFolder" or "AmbientLight" or "DirectionLight" && feature.StructuralDefinition is not null;

    internal string? VerifiedStructureBlocker()
    {
        if (Configurations is not [var configuration] || configuration != Configuration)
            return "Only a single fully observed assembly configuration is qualified.";
        if (Features is not { } features)
            return "The native ordinary assembly feature inventory was not verified.";
        var unsupported = features.Where(item => !IsSupportedOrdinaryFeature(item))
            .Select(item => $"{item.Type} '{item.Name[..Math.Min(item.Name.Length, 60)]}'").Distinct(StringComparer.Ordinal).Take(16).ToArray();
        if (unsupported.Length != 0)
            return "Ordinary features outside the verified native graph: " + string.Join(", ", unsupported) + ".";
        if (Components.Any(item => string.IsNullOrWhiteSpace(item.Name) || item.Name.Contains('/') ||
            string.IsNullOrWhiteSpace(item.Configuration) || item.Suppression is < 0 or > 4 ||
            item.Suppression is 2 or 3 && (item.DocumentDirty is null || item.Transform is null) ||
            (!item.Virtual && !Path.IsPathFullyQualified(item.Path)) ||
            (!ClosedStepPlan.IsPartLeaf(Path.GetFileName(item.Path)) &&
                !(item.Virtual && item.Path.Length == 0 && item.DocumentDirty is not null))))
            return "The current graph includes nested, non-part, or incompletely identified component occurrences.";
        if (Mates.Any(mate => !IsSupportedMate(mate)))
            return "A native mate definition or endpoint is outside the verified graph.";
        if (EquationSettings is null || EquationSettings.LinkToFile || EquationSettings.DisabledCount != 0)
            return "The assembly's external or disabled equation definitions cannot be verified.";
        return null;
    }

    internal string Fingerprint() => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, AgentWritePreflight.Wire)));

    internal bool EquivalentCopy(AgentAssemblySnapshot candidate, double tolerance,
        IReadOnlyDictionary<string, string>? pathRemap = null) =>
        Configuration == candidate.Configuration && SameEquations(candidate) && SameFeatures(candidate) &&
        SameConfigurations(candidate) &&
        Components.Length == candidate.Components.Length && Mates.Length == candidate.Mates.Length &&
        Components.Zip(candidate.Components).All(pair => SameCopyOccurrence(pair.First, pair.Second, tolerance, pathRemap)) &&
        Mates.Zip(candidate.Mates).All(pair => SameCopyMate(pair.First, pair.Second));

    private static bool SameCopyOccurrence(AssemblyOccurrence source, AssemblyOccurrence copy, double tolerance,
        IReadOnlyDictionary<string, string>? pathRemap = null)
    {
        var path = pathRemap?.GetValueOrDefault(source.Path) ?? source.Path;
        return SameOccurrence(source with { Path = path }, copy) && SameTransform(source.Transform, copy.Transform, tolerance);
    }

    private static bool SameCopyMate(AssemblyMate source, AssemblyMate copy) =>
        IsSupportedMate(source) && IsSupportedMate(copy) && SameMate(source, copy, compareEntityTokens: false);

    internal string DescribeCopyDifference(AgentAssemblySnapshot candidate, double tolerance)
    {
        const int cap = 4;
        List<string> differences = [];
        if (!SameConfigurations(candidate)) differences.Add("configurations");
        if (!SameEquations(candidate)) differences.Add("equations");
        if (!SameFeatures(candidate))
        {
            differences.Add("ordinary features or properties");
            differences.AddRange((Features ?? []).Zip(candidate.Features ?? []).Where(pair => !SameFeature(pair.First, pair.Second))
                .Take(cap).Select(pair => $"feature '{Short(pair.First.Name)}' ({pair.First.Type}) -> '{Short(pair.Second.Name)}' ({pair.Second.Type})"));
        }

        if (Components.Length != candidate.Components.Length)
            differences.Add($"occurrence count {Components.Length} -> {candidate.Components.Length}");
        foreach (var (source, copy) in Components.Zip(candidate.Components)
            .Where(pair => !SameCopyOccurrence(pair.First, pair.Second, tolerance)).Take(cap))
        {
            List<string> fields = [];
            if (source.Name != copy.Name) fields.Add("name");
            if (!PathIdentity.Comparer.Equals(source.Path, copy.Path)) fields.Add("path");
            if (source.Configuration != copy.Configuration) fields.Add("configuration");
            if (source.Suppression != copy.Suppression) fields.Add("suppression");
            if (source.Fixed != copy.Fixed) fields.Add("fixed");
            if (source.Virtual != copy.Virtual) fields.Add("virtual");
            if ((source.DocumentDirty is null) != (copy.DocumentDirty is null)) fields.Add("loaded");
            if (!SameTransform(source.Transform, copy.Transform, tolerance)) fields.Add("transform");
            differences.Add($"occurrence {Occurrence(source)} -> {Occurrence(copy)} [{string.Join(", ", fields)}]");
        }

        if (Mates.Length != candidate.Mates.Length) differences.Add($"mate count {Mates.Length} -> {candidate.Mates.Length}");
        differences.AddRange(Mates.Zip(candidate.Mates).Where(pair => !SameCopyMate(pair.First, pair.Second)).Take(cap)
            .Select(pair => $"mate {Mate(pair.First)} -> {Mate(pair.Second)}"));
        return string.Join("; ", differences);

        static string Short(string value) => value.Length <= 112 ? value : "…" + value[^112..];
        static string Occurrence(AssemblyOccurrence item) =>
            $"'{Short(item.Name)}' ({Short(item.Path)}, configuration '{Short(item.Configuration)}', " +
            $"suppression {item.Suppression}, loaded {item.DocumentDirty is not null}, virtual {item.Virtual})";
        static string Mate(AssemblyMate item) =>
            $"'{Short(item.Name)}' [{string.Join(", ", item.Endpoints.Take(4).Select(endpoint =>
                $"{Short(endpoint.Component)}:{endpoint.Type}:{Short(endpoint.PortableEntity ?? "-")}"))}]";
    }

    internal AssemblyDifference Compare(ModelDoc2 model, AgentAssemblySnapshot after, double tolerance)
    {
        using var flag = JobCommandScope.Reads();
        using var reads = new AssemblyReads();
        var extension = reads.Keep(model.Extension);
        var currentComponents = after.Components.ToDictionary(item => item.Name, StringComparer.Ordinal);
        var currentMates = after.Mates.ToDictionary(item => item.Name, StringComparer.Ordinal);
        var removedComponents = new List<AssemblyOccurrence>();
        var removedMates = new List<AssemblyMate>();
        var changedComponents = new List<AssemblyStateChange<AssemblyOccurrence>>();
        var changedMates = new List<AssemblyStateChange<AssemblyMate>>();
        var moved = new List<AssemblyStateChange<AssemblyOccurrence>>();
        OccurrenceIdentityIndex<AssemblyOccurrence>? suppressedIndex = null;
        foreach (var before in Components)
        {
            var component = ResolveOccurrenceReference(extension, before.Identity, reads, out bool suppressed);
            var current = component is not null && currentComponents.TryGetValue(component.Name2, out var named) &&
                SameIdentity(extension, before.Identity, named.Identity) ? named :
                suppressed ? (suppressedIndex ??= new(extension, after.Components
                    .Where(item => item.Suppression == (int)swComponentSuppressionState_e.swComponentSuppressed &&
                        !item.Name.Contains('/')).Select(item => (item.Identity, item)))).Find(before.Identity) : null;
            if (current is null)
            {
                removedComponents.Add(before);
                continue;
            }
            if (!currentComponents.Remove(current.Name))
                throw new IOException("Two recorded component identities matched the same current occurrence.");
            current = current with { Identity = before.Identity };
            if (!SameOccurrence(before, current))
                changedComponents.Add(new(before, current));
            if (HasMoved(before, current, tolerance))
                moved.Add(new(before, current));
        }
        foreach (var before in Mates)
        {
            if (Resolve(extension, before.Identity, reads) is not Feature feature ||
                !currentMates.Remove(feature.Name, out var current))
            {
                removedMates.Add(before);
                continue;
            }
            current = current with { Identity = before.Identity };
            if (!SameMate(before, current, extension: extension))
                changedMates.Add(new(before, current));
        }
        return new(new(currentComponents.Values.ToArray(), currentMates.Values.ToArray()),
            new(removedComponents.ToArray(), removedMates.ToArray()),
            changedComponents.ToArray(), changedMates.ToArray(), moved.ToArray(), !SameEquations(after),
            SameFeatures(after) ? null : new(Features ?? [], after.Features ?? []), !SameConfigurations(after));
    }

    internal static object? Resolve(ModelDocExtension extension, string identity, AssemblyReads reads)
    {
        var item = reads.Keep(extension.GetObjectByPersistReference3(Convert.FromBase64String(identity), out var status));
        return status == 0 ? item : null;
    }

    internal static string? TryComponentOrigin(Component2 owner, ModelDoc2 source, ModelDocExtension sourceExtension,
        ModelDocExtension assemblyExtension, object endpoint, string endpointToken, AssemblyReads reads, Action guardWalk,
        out string? failure, MateSources.Source? known = null)
    {
        // A mate's external sketch point may not translate from assembly to part.
        // Find the native origin in the source graph, then translate it into this occurrence.
        Feature? origin = null;
        if (known is not null)
            origin = known.Origin();
        else
            for (var item = reads.Keep(source.FirstFeature()); item is not null;)
            {
                guardWalk();
                if (item is not Feature feature)
                    throw new IOException("The mate source feature graph contains an unreadable entry.");
                if (feature.GetTypeName2() == "OriginProfileFeature")
                {
                    if (origin is not null)
                        throw new IOException("The mate source contains multiple native origin features.");
                    origin = feature;
                }
                item = reads.Keep(feature.GetNextFeature());
            }
        failure = origin is null ? "The source origin feature is absent." : "The source origin sketch did not return a point.";
        if (origin is null || (known is null ? OriginPoint(origin) : known.OriginPoint(() => OriginPoint(origin))) is not { } sourcePoint)
            return null;

        var direct = reads.Keep(owner.GetCorresponding(sourcePoint));
        if (!MatchesEndpoint(direct))
        {
            var mapped = reads.Keep(owner.GetCorresponding(origin));
            var mappedPoint = mapped is Feature occurrenceOrigin && occurrenceOrigin.GetTypeName2() == "OriginProfileFeature"
                ? OriginPoint(occurrenceOrigin) : null;
            if (!MatchesEndpoint(mappedPoint))
            {
                failure = $"The source origin did not map to the mate endpoint (direct point {direct is SketchPoint}, " +
                    $"mapped feature {mapped is Feature}, mapped feature point {mappedPoint is not null}).";
                return null;
            }
        }

        // The unique point belongs to this reserved feature. Use the durable feature identity
        // as the portable anchor, just as for datum planes.
        failure = "The source origin feature did not round-trip its persistent identity.";
        var sourceToken = TryToken(sourceExtension, origin);
        if (sourceToken.Length == 0 || Resolve(sourceExtension, sourceToken, reads) is not Feature rebound ||
            rebound.GetTypeName2() != "OriginProfileFeature")
            return null;
        var reboundToken = TryToken(sourceExtension, rebound);
        if (reboundToken.Length == 0 || !SameIdentity(sourceExtension, sourceToken, reboundToken))
            return null;
        failure = null;
        return sourceToken;

        SketchPoint? OriginPoint(Feature feature)
        {
            if (reads.Keep(feature.GetSpecificFeature2()) is not Sketch sketch)
                return null;
            var points = ReadNativeArray(sketch.GetSketchPoints2(), "mate origin points");
            reads.KeepAll(points);
            if (points.Length > 1)
                throw new IOException("A native origin sketch contains multiple points.");
            return points.Length == 1 ? points[0] as SketchPoint : null;
        }

        bool MatchesEndpoint(object? mapped)
        {
            if (mapped is not SketchPoint)
                return false;
            if (ReferenceEquals(endpoint, mapped))
                return true;
            var mappedToken = TryToken(assemblyExtension, mapped);
            return mappedToken.Length != 0 && SameIdentity(assemblyExtension, endpointToken, mappedToken);
        }
    }

    // What one read learns once about each source document its mate ends come from, keyed by the document's COM identity. Only
    // what belongs to the source alone is kept: mapping into an occurrence, and the tests that exactly one object maps, stay per
    // mate end. Every object is held by the read's own AssemblyReads, and nothing outlives the read.
    internal sealed class MateSources(AssemblyReads reads, Action guardWalk) : IDisposable
    {
        private readonly Dictionary<nint, Source> _sources = [];

        internal Source Of(ModelDoc2 model, ModelDocExtension? extension = null)
        {
            var identity = Marshal.GetIUnknownForObject(model);
            if (_sources.TryGetValue(identity, out var known))
            {
                Marshal.Release(identity);
                return known;
            }

            // The reference held until disposal keeps the address from being given to another object.
            var source = new Source(model, extension, reads, guardWalk);
            _sources.Add(identity, source);
            return source;
        }

        public void Dispose()
        {
            foreach (var identity in _sources.Keys)
                Marshal.Release(identity);
            _sources.Clear();
        }

        internal sealed class Plane(Feature feature, AssemblyReads reads, Func<ModelDocExtension> extension)
        {
            private object? _specific;
            private bool _specificRead;
            private string? _name, _token;

            internal Feature Feature => feature;

            internal object? Specific
            {
                get
                {
                    if (!_specificRead)
                    {
                        _specific = reads.Keep(feature.GetSpecificFeature2());
                        _specificRead = true;
                    }

                    return _specific;
                }
            }

            internal string Name => _name ??= feature.Name;

            internal string Token => _token ??= AgentAssemblySnapshot.Token(extension(), feature);
        }

        internal sealed class Source(ModelDoc2 model, ModelDocExtension? extension, AssemblyReads reads, Action guardWalk)
        {
            private ModelDocExtension? _extension = extension;
            private string? _configuration;
            private bool _configurationRead;
            private List<(Feature Feature, string Type)>? _features;
            private Plane[]? _planes;
            private Feature? _origin;
            private bool _originRead, _originPointRead;
            private SketchPoint? _originPoint;
            private Face2[]? _faces;
            private readonly Dictionary<Face2, string> _faceTokens = new(ReferenceEqualityComparer.Instance);

            internal ModelDocExtension Extension => _extension ??= reads.Keep(model.Extension);

            internal string? ActiveConfiguration
            {
                get
                {
                    if (!_configurationRead)
                    {
                        _configuration = reads.Keep(model.GetActiveConfiguration() as Configuration)?.Name;
                        _configurationRead = true;
                    }

                    return _configuration;
                }
            }

            internal Plane[] Planes() => _planes ??= [.. Features("A native assembly feature graph entry was unreadable.")
                .Where(item => item.Type == "RefPlane").Select(item => new Plane(item.Feature, reads, () => Extension))];

            internal Feature? Origin()
            {
                if (_originRead)
                    return _origin;
                var origins = Features("The mate source feature graph contains an unreadable entry.")
                    .Where(item => item.Type == "OriginProfileFeature").Take(2).ToArray();
                if (origins.Length > 1)
                    throw new IOException("The mate source contains multiple native origin features.");
                _origin = origins.Length == 0 ? null : origins[0].Feature;
                _originRead = true;
                return _origin;
            }

            internal SketchPoint? OriginPoint(Func<SketchPoint?> read)
            {
                if (!_originPointRead)
                {
                    _originPoint = read();
                    _originPointRead = true;
                }

                return _originPoint;
            }

            internal Face2[] Faces(PartDoc part, Func<PartDoc, IEnumerable<Face2>> list) => _faces ??= [.. list(part)];

            internal string FaceToken(Face2 face)
            {
                if (!_faceTokens.TryGetValue(face, out var token))
                    _faceTokens.Add(face, token = Token(Extension, face));
                return token;
            }

            // The source's top-level features with their types, walked once.
            private List<(Feature Feature, string Type)> Features(string unreadable)
            {
                if (_features is not null)
                    return _features;
                var listed = new List<(Feature, string)>();
                for (var item = reads.Keep(model.FirstFeature()); item is not null;)
                {
                    guardWalk();
                    if (item is not Feature feature)
                        throw new IOException(unreadable);
                    listed.Add((feature, feature.GetTypeName2()));
                    item = reads.Keep(feature.GetNextFeature());
                }

                return _features = listed;
            }
        }
    }

    internal static Component2? ResolveOccurrence(AssemblyDoc assembly, ModelDocExtension extension, string identity,
        AssemblyReads reads, Func<string, Component2?>? findSuppressed = null)
    {
        var resolved = ResolveOccurrenceReference(extension, identity, reads, out bool suppressed);
        if (resolved is not null || !suppressed)
            return resolved;

        return findSuppressed is null ? SuppressedOccurrences(assembly, extension, reads).Find(identity) :
            findSuppressed(identity);
    }

    internal static OccurrenceIdentityIndex<Component2> SuppressedOccurrences(AssemblyDoc assembly,
        ModelDocExtension extension, AssemblyReads reads)
    {
        // A suppressed occurrence can still be enumerated with an exact token on an otherwise readable graph.
        var raw = ReadNativeArray(assembly.GetComponents(true), "direct assembly occurrences");
        reads.KeepAll(raw);
        if (raw.Length > 65_536 || assembly.GetComponentCount(true) != raw.Length || raw.Any(item => item is not Component2))
            throw new IOException("SolidWorks returned an incomplete direct occurrence inventory during persistent rebind.");
        return new(extension, raw.Cast<Component2>()
            .Where(component => component.GetSuppression2() == (int)swComponentSuppressionState_e.swComponentSuppressed)
            .Select(component => (Token(extension, component), component)));
    }

    private static Component2? ResolveOccurrenceReference(ModelDocExtension extension, string identity, AssemblyReads reads,
        out bool suppressed)
    {
        var found = reads.Keep(extension.GetObjectByPersistReference3(Convert.FromBase64String(identity), out var status));
        suppressed = status == (int)swPersistReferencedObjectStates_e.swPersistReferencedObject_Suppressed;
        if (status != 0)
            return null;
        var component = found as Component2 ?? (found is Feature feature ? reads.Keep(feature.GetSpecificFeature2()) as Component2 : null);
        return component is not null && SameIdentity(extension, identity, Token(extension, component)) ? component : null;
    }

    internal static bool SameOccurrence(AssemblyOccurrence left, AssemblyOccurrence right) =>
        left.Name == right.Name && PathIdentity.Comparer.Equals(left.Path, right.Path) &&
        left.Configuration == right.Configuration && left.Suppression == right.Suppression &&
        left.Fixed == right.Fixed && left.Virtual == right.Virtual &&
        (left.DocumentDirty is null) == (right.DocumentDirty is null) &&
        (left.Transform is null) == (right.Transform is null);

    internal static bool HasMoved(AssemblyOccurrence before, AssemblyOccurrence after, double tolerance) =>
        before.Transform is not null && after.Transform is not null && !SameTransform(before.Transform, after.Transform, tolerance);

    internal static bool SameMate(AssemblyMate left, AssemblyMate right, bool compareEntityTokens = true,
        ModelDocExtension? extension = null) =>
        left.Name == right.Name && left.Type == right.Type && left.Suppressed == right.Suppressed &&
        left.Error == right.Error && left.Warning == right.Warning && left.Dimensions.SequenceEqual(right.Dimensions) &&
        left.NativeType == right.NativeType && left.Alignment == right.Alignment && left.Flipped == right.Flipped &&
        left.RotationLocked == right.RotationLocked && left.FirstArcCondition == right.FirstArcCondition &&
        left.SecondArcCondition == right.SecondArcCondition && left.Definition == right.Definition &&
        left.Endpoints.Length == right.Endpoints.Length && left.Endpoints.Zip(right.Endpoints).All(pair =>
            pair.First.Component == pair.Second.Component && pair.First.Type == pair.Second.Type &&
            (compareEntityTokens ? SameEntity(pair.First.Entity, pair.Second.Entity, extension) :
                pair.First.PortableEntity is not null && pair.First.PortableEntity == pair.Second.PortableEntity));

    internal bool SameConfigurations(AgentAssemblySnapshot other) =>
        Configuration == other.Configuration && (Configurations ?? []).SequenceEqual(other.Configurations ?? [], StringComparer.Ordinal);

    private bool SameEquations(AgentAssemblySnapshot other) =>
        EquationSettings == other.EquationSettings && Equations.SequenceEqual(other.Equations);

    private bool SameFeatures(AgentAssemblySnapshot other)
    {
        var left = Features ?? [];
        var right = other.Features ?? [];
        return (Properties ?? []).SequenceEqual(other.Properties ?? []) &&
            left.Length == right.Length && left.Zip(right).All(pair => SameFeature(pair.First, pair.Second));
    }

    private static bool SameFeature(AssemblyFeature before, AssemblyFeature after) =>
        before with { Dimensions = after.Dimensions } == after && before.Dimensions.SequenceEqual(after.Dimensions);

    internal static object?[] ReadNativeArray(object? value, string description) => value switch
    {
        null => [],
        object?[] items => items,
        _ => throw new IOException($"SolidWorks returned an unsupported native array for {description}."),
    };

    private static bool SameEntity(string left, string right, ModelDocExtension? extension) =>
        left == right || extension is not null && left.Length != 0 && right.Length != 0 &&
        extension.IsSamePersistentID(Convert.FromBase64String(left), Convert.FromBase64String(right)) == (int)swObjectEquality.swObjectSame;

    internal static bool SameTransform(double[]? left, double[]? right, double tolerance) =>
        left is null || right is null ? left is null && right is null :
        left.Length == right.Length && left.Zip(right).All(pair => Math.Abs(pair.First - pair.Second) <= tolerance);

    private static string? MateDefinition(int type, string featureType, object? definition, Mate2 mate, int alignment,
        AssemblyMateEndpoint[] endpoints) => definition switch
    {
        AngleMateFeatureData angle when !angle.IsAdvancedMate && angle.ReferenceEntity is null =>
            JsonSerializer.Serialize(new { Angle = LivePartStructure.Unsigned(angle.Angle), angle.FlipDimension, angle.MateAlignment }),
        DistanceMateFeatureData distance when type == (int)swMateType_e.swMateDISTANCE =>
            DistanceDefinition(featureType, distance, alignment, endpoints),
        GearMateFeatureData gear => JsonSerializer.Serialize(new { gear.GearRatioNumerator, gear.GearRatioDenominator, gear.Reverse }),
        ConcentricMateFeatureData concentric => JsonSerializer.Serialize(new { concentric.LockRotation, concentric.MateAlignment }),
        CoincidentMateFeatureData when type == (int)swMateType_e.swMateCOINCIDENT => "coincident",
        ParallelMateFeatureData when type == (int)swMateType_e.swMatePARALLEL =>
            JsonSerializer.Serialize(new
            {
                MaximumVariation = LivePartStructure.Unsigned(mate.MaximumVariation),
                MinimumVariation = LivePartStructure.Unsigned(mate.MinimumVariation),
            }),
        PerpendicularMateFeatureData when type == (int)swMateType_e.swMatePERPENDICULAR => "perpendicular",
        _ => null,
    };

    internal static string? DistanceDefinition(string featureType, DistanceMateFeatureData distance, int alignment,
        AssemblyMateEndpoint[] endpoints)
    {
        if (distance.IsAdvancedMate)
            return null;
        if (featureType != "MateDistanceDim" || !IsExternalPointPlane(endpoints))
            return JsonSerializer.Serialize(new
            {
                Distance = LivePartStructure.Unsigned(distance.Distance), distance.FlipDimension, distance.MateAlignment,
            });

        // SolidWorks 2024 SP5 returns out-of-enum and unstable MateAlignment on this
        // feature-data object. The same alignment comes from IMate2.Alignment, which
        // is validated here and compared by SameMate for every snapshot.
        if (!IsVerifiedAlignment(alignment))
            return null;
        return JsonSerializer.Serialize(new
        {
            Distance = LivePartStructure.Unsigned(distance.Distance), distance.FlipDimension, MateAlignment = alignment,
        });
    }

    private static bool IsVerifiedAlignment(int? alignment) => alignment is
        (int)swMateAlign_e.swMateAlignALIGNED or (int)swMateAlign_e.swMateAlignANTI_ALIGNED or
        (int)swMateAlign_e.swMateAlignCLOSEST;

    private static bool IsExternalPointPlane(AssemblyMateEndpoint[] endpoints)
    {
        const int point = (int)swSelectType_e.swSelEXTSKETCHPOINTS;
        const int plane = (int)swSelectType_e.swSelDATUMPLANES;
        return endpoints is [{ Type: point }, { Type: plane }] or [{ Type: plane }, { Type: point }];
    }

    internal static bool IsSupportedMate(AssemblyMate mate) =>
        mate.NativeType is (int)swMateType_e.swMateCOINCIDENT or (int)swMateType_e.swMateCONCENTRIC or
            (int)swMateType_e.swMatePARALLEL or (int)swMateType_e.swMatePERPENDICULAR or
            (int)swMateType_e.swMateANGLE or (int)swMateType_e.swMateDISTANCE or (int)swMateType_e.swMateGEAR &&
        mate.Alignment is not null && mate.Definition is not null && !mate.Suppressed && mate.Endpoints.Length >= 2 &&
        (mate.NativeType != (int)swMateType_e.swMateDISTANCE || mate.Type != "MateDistanceDim" ||
            !IsExternalPointPlane(mate.Endpoints) || IsVerifiedAlignment(mate.Alignment)) &&
        mate.Endpoints.All(endpoint => endpoint.Entity.Length != 0 && endpoint.PortableEntity is not null);

    internal static bool SameIdentity(ModelDocExtension extension, string left, string right) => SameEntity(left, right, extension);

    internal static string Token(ModelDocExtension extension, object entity)
    {
        var token = TryToken(extension, entity);
        return token.Length != 0 ? token : throw new IOException("A native assembly object did not provide a persistent identity.");
    }

    private static string TryToken(ModelDocExtension extension, object entity) =>
        extension.GetPersistReference3(entity) is byte[] { Length: > 0 } bytes ? Convert.ToBase64String(bytes) : "";

    private static void RequireUniqueNames(IEnumerable<string> names, string kind)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (names.Any(name => string.IsNullOrEmpty(name) || !seen.Add(name)))
            throw new IOException($"The assembly returned missing or duplicate {kind} names.");
    }
}

/// <summary>Reuses one observed set of suppressed occurrences and bounds native token comparisons.</summary>
internal sealed class OccurrenceIdentityIndex<T> where T : class
{
    private const int ComparisonLimit = 4 * 65_536;
    private readonly ModelDocExtension _extension;
    private readonly Dictionary<string, T> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, T?> _semantic = new(StringComparer.Ordinal);
    private int _remaining = ComparisonLimit;

    internal OccurrenceIdentityIndex(ModelDocExtension extension, IEnumerable<(string Identity, T Item)> entries)
    {
        _extension = extension;
        foreach (var (identity, item) in entries)
            if (!_entries.TryAdd(identity, item))
                throw new IOException("A persistent component token matched more than one direct occurrence.");
    }

    internal T? Find(string identity)
    {
        if (_semantic.TryGetValue(identity, out var prior))
            return prior;

        // An exact entry does not prove that another raw encoding is not an alias.
        T? match = _entries.GetValueOrDefault(identity);
        foreach (var (token, item) in _entries)
        {
            if (token == identity)
                continue;
            if (_remaining-- <= 0)
                throw new IOException("Suppressed component identities exceeded the native comparison budget for this observation.");
            if (!AgentAssemblySnapshot.SameIdentity(_extension, identity, token))
                continue;
            if (match is not null)
                throw new IOException("A persistent component token matched more than one direct occurrence.");
            match = item;
        }
        _semantic.Add(identity, match);
        return match;
    }
}

internal sealed class AssemblyReads : IDisposable
{
    private readonly List<object> _objects = [];

    internal T Keep<T>(T value)
    {
        if (value is not null)
            _objects.Add(value);
        return value;
    }

    internal void KeepAll(IEnumerable<object?> items)
    {
        foreach (var item in items)
            _ = Keep(item);
    }

    public void Dispose()
    {
        for (var index = _objects.Count - 1; index >= 0; index--)
            ComObjects.Release(_objects[index]);
        _objects.Clear();
    }
}
