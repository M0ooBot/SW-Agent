using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Core.Safety;
using SwAgent.Host.Documents;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class AgentAssemblyEditTests
{
    [Fact]
    public void Point_plane_distance_copy_uses_authoritative_alignment_and_checks_other_constraints()
    {
        const int distanceType = (int)swMateType_e.swMateDISTANCE;
        const int closest = (int)swMateAlign_e.swMateAlignCLOSEST;
        AssemblyMateEndpoint[] endpoints =
        [
            new("P-1", "point", (int)swSelectType_e.swSelEXTSKETCHPOINTS, "component-origin:point"),
            new("Layout-1", "plane", (int)swSelectType_e.swSelDATUMPLANES, "component-plane:plane"),
        ];
        var mate = Read(closest);
        var graph = new AgentAssemblySnapshot("Default", [], [mate], []);
        Assert.True(graph.EquivalentCopy(graph with { Mates = [Read(closest)] }, AgentAssemblySnapshot.DefaultTolerance));
        Reject(Read((int)swMateAlign_e.swMateAlignALIGNED));
        Reject(Read(closest, length: .006));
        Reject(Read(closest, flip: false));
        Reject(mate with { Dimensions = [.006] });
        Reject(mate with { FirstArcCondition = 1 });
        Reject(mate with { SecondArcCondition = 1 });
        Reject(mate with { Flipped = false });
        Reject(mate with { Endpoints = [endpoints[1], endpoints[0]] });
        Reject(mate with { Endpoints = [endpoints[0], endpoints[1] with { PortableEntity = "component-plane:other" }] });

        var invalid = Read(262888);
        Assert.Null(invalid.Definition);
        Assert.False(AgentAssemblySnapshot.IsSupportedMate(invalid with { Definition = mate.Definition }));
        Reject(invalid);
        Reject(Read(closest, advanced: true));

        void Reject(AssemblyMate actual) =>
            Assert.False(graph.EquivalentCopy(graph with { Mates = [actual] }, AgentAssemblySnapshot.DefaultTolerance));

        AssemblyMate Read(int alignment, double length = .005, bool flip = true, bool advanced = false)
        {
            var native = StandIn.Create<Mate2>(("get_Alignment", _ => alignment));
            var definition = StandIn.Create<DistanceMateFeatureData>(
                ("get_IsAdvancedMate", _ => advanced), ("get_Distance", _ => length),
                ("get_FlipDimension", _ => flip),
                ("get_MateAlignment", _ => throw new InvalidOperationException("The unstable getter must never be called.")));
            int actualAlignment = native.Alignment;
            return new("mate", "Distance1", "MateDistanceDim", false, 0, false, [.005], endpoints,
                distanceType, actualAlignment, Flipped: true, FirstArcCondition: 0, SecondArcCondition: 0,
                Definition: AgentAssemblySnapshot.DistanceDefinition("MateDistanceDim", definition, actualAlignment, endpoints));
        }
    }

    [Fact]
    public void Other_distance_geometries_keep_their_existing_definition_alignment_witness()
    {
        AssemblyMateEndpoint[] endpoints =
        [
            new("First-1", "first", (int)swSelectType_e.swSelDATUMPLANES, "component-plane:first"),
            new("Second-1", "second", (int)swSelectType_e.swSelDATUMPLANES, "component-plane:second"),
        ];
        var distance = StandIn.Create<DistanceMateFeatureData>(
            ("get_IsAdvancedMate", _ => false), ("get_Distance", _ => .005),
            ("get_FlipDimension", _ => false), ("get_MateAlignment", _ => 1));

        var definition = AgentAssemblySnapshot.DistanceDefinition("MateDistanceDim", distance, 2, endpoints);

        Assert.Equal("""{"Distance":0.005,"FlipDimension":false,"MateAlignment":1}""", definition);
    }

    [Theory]
    [InlineData(true, true, true, false, true)]
    [InlineData(false, true, true, false, true)]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, true, true, true, false)]
    public void Component_origin_requires_exact_occurrence_mapping_and_a_unique_persistent_source(
        bool direct, bool matchesOccurrence, bool sourceResolves, bool ambiguousSource, bool accepted)
    {
        var endpoint = StandIn.Create<SketchPoint>();
        var occurrencePoint = StandIn.Create<SketchPoint>();
        var sourcePoint = StandIn.Create<SketchPoint>();
        var sourceSketch = StandIn.Create<Sketch>((nameof(Sketch.GetSketchPoints2), _ => new object[] { sourcePoint }));
        var occurrenceSketch = StandIn.Create<Sketch>((nameof(Sketch.GetSketchPoints2), _ => new object[] { occurrencePoint }));
        var duplicate = StandIn.Create<Feature>((nameof(Feature.GetTypeName2), _ => "OriginProfileFeature"));
        var sourceOrigin = StandIn.Create<Feature>(
            (nameof(Feature.GetTypeName2), _ => "OriginProfileFeature"),
            (nameof(Feature.GetSpecificFeature2), _ => sourceSketch),
            (nameof(Feature.GetNextFeature), _ => ambiguousSource ? duplicate : null));
        var occurrenceOrigin = StandIn.Create<Feature>(
            (nameof(Feature.GetTypeName2), _ => "OriginProfileFeature"),
            (nameof(Feature.GetSpecificFeature2), _ => occurrenceSketch));
        var source = StandIn.Create<ModelDoc2>((nameof(ModelDoc2.FirstFeature), _ => sourceOrigin));
        var owner = StandIn.Create<Component2>((nameof(Component2.GetCorresponding), args =>
        {
            if (ReferenceEquals(args[0], sourceOrigin))
                return occurrenceOrigin;
            Assert.Same(sourcePoint, args[0]);
            return direct ? occurrencePoint : null;
        }));
        var assemblyExtension = StandIn.Create<ModelDocExtension>(
            (nameof(ModelDocExtension.GetPersistReference3), args =>
            {
                Assert.Same(occurrencePoint, args[0]);
                return new byte[] { 2 };
            }),
            (nameof(ModelDocExtension.IsSamePersistentID), _ =>
                matchesOccurrence ? (int)swObjectEquality.swObjectSame : (int)swObjectEquality.swObjectNotSame));
        var sourceExtension = StandIn.Create<ModelDocExtension>(
            (nameof(ModelDocExtension.GetPersistReference3), args =>
            {
                Assert.Same(sourceOrigin, args[0]);
                return new byte[] { 3 };
            }),
            (nameof(ModelDocExtension.GetObjectByPersistReference3), args =>
            {
                args[1] = sourceResolves ? 0 : 1;
                return sourceResolves ? sourceOrigin : null;
            }));
        using var reads = new AssemblyReads();
        string? Bind() => AgentAssemblySnapshot.TryComponentOrigin(owner, source, sourceExtension, assemblyExtension,
            endpoint, "AQ==", reads, () => { }, out _);

        if (ambiguousSource)
            Assert.Throws<IOException>(Bind);
        else
            Assert.Equal(accepted ? "Aw==" : null, Bind());
    }

    [Fact]
    public void Undeclared_options_use_the_default_scope()
    {
        var options = AssemblyEditOptions.Read(new JsonObject());
        Assert.False(options.PreserveExisting);
        Assert.False(options.ExpectNoNetChange);
        Assert.False(options.DiscardUnsaved);
        Assert.Empty(options.MayChange);
        Assert.Equal(AgentAssemblySnapshot.DefaultTolerance, options.TransformTolerance);
    }

    [Theory]
    [InlineData("""{"preserveExisting":"true"}""")]
    [InlineData("""{"expectNoNetChange":null}""")]
    [InlineData("""{"transformTolerance":-1}""")]
    [InlineData("""{"transformTolerance":"1e-9"}""")]
    [InlineData("""{"mayChange":[7]}""")]
    public void Invalid_scope_options_are_refused(string payload)
    {
        Assert.Throws<ArgumentException>(() => AssemblyEditOptions.Read(JsonNode.Parse(payload)!.AsObject()));
    }

    [Fact]
    public void Assembly_copy_matches_new_native_tokens_at_the_approved_paths_and_tolerance()
    {
        var part = new AssemblyOccurrence("source", "Part-1", @"C:\fixture\Part.sldprt", "Default", 2, true, false,
            [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], true);
        var mate = new AssemblyMate("sourceMate", "Angle1", "MatePlanarAngleDim", false, 0, false, [0.4],
            [new(part.Name, "sourceEntity", 1, "component-plane:Front Plane"), new("", "sourcePlane", 1, "assembly-plane:Top Plane")], NativeType: 6, Alignment: 0, Definition: "angle");
        var source = new AgentAssemblySnapshot("Default", [part], [mate], [new("\"Drive\" = 30deg", true, 30)]);
        var translated = part.Transform!.ToArray();
        translated[9] += 1e-10;
        var copy = source with
        {
            Components = [part with { Identity = "copy", Path = @"C:\saved\Part.sldprt", Transform = translated, DocumentDirty = false }],
            Mates = [mate with { Identity = "copyMate", Endpoints = [new(part.Name, "copyEntity", 1, "component-plane:Front Plane"), new("", "copyPlane", 1, "assembly-plane:Top Plane")] }],
        };
        Assert.False(source.EquivalentCopy(copy, AgentAssemblySnapshot.DefaultTolerance));
        var remap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [part.Path] = copy.Components[0].Path };
        Assert.True(source.EquivalentCopy(copy, AgentAssemblySnapshot.DefaultTolerance, remap));
        Assert.False(source.EquivalentCopy(copy, 1e-12, remap));
        Assert.False(source.EquivalentCopy(copy with { Mates = [mate with { Endpoints = [new(part.Name, "new", 1, "component-plane:Top Plane"), mate.Endpoints[1]] }] }, 1e-9, remap));
        Assert.False(source.EquivalentCopy(copy with { Equations = [new("\"Drive\" = 31deg", true, 31)] }, 1e-9, remap));
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(4, false, false)]
    [InlineData(2, true, true)]
    public void Complete_direct_part_occurrences_allow_nonresolved_and_virtual_states(int suppression, bool virtualPart, bool loaded)
    {
        string path = virtualPart ? @"C:\fixture\Part^Drive.sldprt" : @"C:\fixture\Part.sldprt";
        var component = new AssemblyOccurrence("token", "Part-1", path, "Default", suppression, false, virtualPart,
            loaded ? new double[16] : null, loaded ? false : null);
        var assembly = new AgentAssemblySnapshot("Default", [component], [], [], Features: [],
            EquationSettings: new(true, true, 0, "", false), Configurations: ["Default"]);

        Assert.Null(assembly.VerifiedStructureBlocker());
        Assert.NotNull((assembly with { Components = [component with { Name = "Sub-1/Part-1" }] }).VerifiedStructureBlocker());
        Assert.NotNull((assembly with { Components = [component with { Path = Path.ChangeExtension(path, ".sldasm") }] }).VerifiedStructureBlocker());
        Assert.NotNull((assembly with { Components = [component with { Suppression = 2, DocumentDirty = null }] }).VerifiedStructureBlocker());
    }

    [Fact]
    public void Model_availability_is_topology_and_a_save_flag_change_alone_is_not()
    {
        var lightweight = new AssemblyOccurrence("token", "Part-1", @"C:\fixture\Part.sldprt", "Default", 1,
            false, false, null, null);
        var loaded = lightweight with { DocumentDirty = false };
        Assert.False(AgentAssemblySnapshot.SameOccurrence(lightweight, loaded));
        Assert.True(AgentAssemblySnapshot.SameOccurrence(loaded, loaded with { DocumentDirty = true }));
    }

    [Fact]
    public void An_unavailable_frame_is_topology_evidence_and_only_known_frame_deltas_are_motion()
    {
        var before = new AssemblyOccurrence("token", "Part-1", @"C:\fixture\Part.sldprt", "Default", 1,
            false, false, null, null);
        var frame = new double[16];
        var observed = before with { Transform = frame };
        Assert.False(AgentAssemblySnapshot.SameOccurrence(before, observed));
        Assert.False(AgentAssemblySnapshot.HasMoved(before, observed, AgentAssemblySnapshot.DefaultTolerance));
        Assert.False(AgentAssemblySnapshot.HasMoved(observed, before, AgentAssemblySnapshot.DefaultTolerance));
        Assert.False(AgentAssemblySnapshot.HasMoved(observed, observed, AgentAssemblySnapshot.DefaultTolerance));
        var shifted = frame.ToArray();
        shifted[9] = 0.02;
        Assert.True(AgentAssemblySnapshot.HasMoved(observed, observed with { Transform = shifted }, AgentAssemblySnapshot.DefaultTolerance));
    }

    [Fact]
    public void A_changed_mate_definition_is_ineligible_for_removal()
    {
        var mate = new AssemblyMate("mate", "Angle1", "MatePlanarAngleDim", false, 0, false, [0.4],
            [new("Part-1", "entity")]);
        Assert.True(AgentAssemblySnapshot.SameMate(mate, mate with { Identity = "new native token" }));
        Assert.False(AgentAssemblySnapshot.SameMate(mate, mate with { Name = "Renamed" }));
        Assert.False(AgentAssemblySnapshot.SameMate(mate, mate with { Dimensions = [0.5] }));
        Assert.False(AgentAssemblySnapshot.SameMate(mate, mate with { Endpoints = [new("Part-1", "other entity")] }));
    }

    [Theory]
    [InlineData("Pattern-1", @"C:\fixture\allowed.sldprt", false, false)]
    [InlineData("Part-1", @"C:\fixture\allowed.sldprt", true, true)]
    [InlineData("Sub-1/Part-1", @"C:\fixture\allowed.sldprt", false, true)]
    [InlineData("Part-1", "", false, false)]
    [InlineData("Part-1", @"C:\fixture\inUse.sldprt", false, false)]
    public void Insertions_require_exact_declared_top_level_nonvirtual_saved_parts(string name, string path, bool virtualPart,
        bool explicitlyDeclared)
    {
        var occurrence = new AssemblyOccurrence("id", name, path, "Default", 2, false, virtualPart, [1], false);
        var changed = new AssemblyDifference(new([occurrence], []), new([], []), [], [], [], false);
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (explicitlyDeclared)
            declared.Add(path);
        Assert.Throws<IOException>(() => AgentWriteAct.ValidateAssemblyDelta(changed, declared));
        if (name == "Pattern-1")
        {
            declared.Add(path);
            AgentWriteAct.ValidateAssemblyDelta(changed, declared);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(0, true)]
    public void Resolving_an_existing_native_occurrence_never_authorizes_rebinding(int beforeSuppression, bool virtualPart)
    {
        var before = new AssemblyOccurrence("token", "Part-1", @"C:\fixture\Part.sldprt", "Default", beforeSuppression,
            false, virtualPart, null, null);
        var after = before with { Suppression = 2, Transform = new double[16], DocumentDirty = false };
        var delta = new AssemblyDifference(new([], []), new([], []), [new(before, after)], [], [], false);
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\fixture\Other.sldprt" };
        AgentWriteAct.ValidateAssemblyDelta(delta, declared);

        Assert.Throws<IOException>(() => AgentWriteAct.ValidateAssemblyDelta(
            delta with { ChangedComponents = [new(before, after with { Path = @"C:\fixture\Other.sldprt" })] }, declared));
        Assert.Throws<IOException>(() => AgentWriteAct.ValidateAssemblyDelta(
            delta with { ChangedComponents = [new(before, after with { Virtual = !virtualPart })] }, declared));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_renamed_occurrence_requires_native_identity_even_through_a_feature_wrapper(bool sameIdentity)
    {
        const string oldIdentity = "AQ==";
        const string currentIdentity = "Ag==";
        var native = StandIn.Create<Component2>(("get_Name2", _ => "Renamed-1"));
        var feature = StandIn.Create<Feature>((nameof(Feature.GetSpecificFeature2), _ => native));
        var extension = StandIn.Create<ModelDocExtension>(
            (nameof(ModelDocExtension.GetObjectByPersistReference3), args =>
            {
                args[1] = 0;
                return feature;
            }),
            (nameof(ModelDocExtension.GetPersistReference3), _ => Convert.FromBase64String(currentIdentity)),
            (nameof(ModelDocExtension.IsSamePersistentID), _ =>
                sameIdentity ? (int)swObjectEquality.swObjectSame : (int)swObjectEquality.swObjectNotSame));
        var model = StandIn.Create<ModelDoc2>(("get_Extension", _ => extension));
        var before = new AssemblyOccurrence(oldIdentity, "Original-1", @"C:\fixture\Part.sldprt", "Default", 0,
            false, false, null, null);
        var baseline = new AgentAssemblySnapshot("Default", [before], [], []);
        var changed = before with { Identity = currentIdentity, Name = "Renamed-1" };
        var difference = baseline.Compare(model, baseline with { Components = [changed] }, AgentAssemblySnapshot.DefaultTolerance);
        if (sameIdentity)
        {
            var entry = Assert.Single(difference.ChangedComponents);
            Assert.Equal("Renamed-1", entry.After.Name);
            Assert.Equal(oldIdentity, entry.After.Identity);
            Assert.Empty(difference.Created.Components);
            Assert.Empty(difference.Removed.Components);
        }
        else
        {
            Assert.Empty(difference.ChangedComponents);
            Assert.Equal(changed, Assert.Single(difference.Created.Components));
            Assert.Equal(before, Assert.Single(difference.Removed.Components));
        }
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void Suppressed_native_reference_uses_only_unique_semantic_identity_in_enumeration(bool sameIdentity, int matches)
    {
        const string identity = "AQ==";
        const string newIdentity = "Ag==";
        var original = new AssemblyOccurrence(identity, "Original-1", @"C:\fixture\Part.sldprt", "Default", 0,
            false, false, null, null);
        var renamed = original with { Name = "Renamed-1", Identity = newIdentity };
        var native = StandIn.Create<Component2>((nameof(Component2.GetSuppression2), _ =>
            (int)swComponentSuppressionState_e.swComponentSuppressed));
        var assembly = StandIn.Create<AssemblyDoc>(
            (nameof(AssemblyDoc.GetComponents), args =>
            {
                Assert.Equal(true, args[0]);
                return Enumerable.Repeat<object>(native, matches).ToArray();
            }),
            (nameof(AssemblyDoc.GetComponentCount), args =>
            {
                Assert.Equal(true, args[0]);
                return matches;
            }));
        var extension = StandIn.Create<ModelDocExtension>(
            (nameof(ModelDocExtension.GetObjectByPersistReference3), args =>
            {
                args[1] = (int)swPersistReferencedObjectStates_e.swPersistReferencedObject_Suppressed;
                return null;
            }),
            (nameof(ModelDocExtension.GetPersistReference3), _ => Convert.FromBase64String(newIdentity)),
            (nameof(ModelDocExtension.IsSamePersistentID), _ =>
                sameIdentity ? (int)swObjectEquality.swObjectSame : (int)swObjectEquality.swObjectNotSame));
        using var reads = new AssemblyReads();
        var model = StandIn.Create<ModelDoc2>(("get_Extension", _ => extension));
        var baseline = new AgentAssemblySnapshot("Default", [original], [], []);
        var after = baseline with
        {
            Components = matches == 1 ? [renamed] : [renamed, renamed with { Name = "Other-1" }],
        };
        if (matches == 2)
        {
            Assert.Throws<IOException>(() => AgentAssemblySnapshot.ResolveOccurrence(assembly, extension, identity, reads));
            Assert.Throws<IOException>(() => baseline.Compare(model, after, AgentAssemblySnapshot.DefaultTolerance));
            return;
        }

        Assert.Same(sameIdentity ? native : null, AgentAssemblySnapshot.ResolveOccurrence(assembly, extension, identity, reads));
        var difference = baseline.Compare(model, after, AgentAssemblySnapshot.DefaultTolerance);
        if (sameIdentity)
        {
            Assert.Equal("Renamed-1", Assert.Single(difference.ChangedComponents).After.Name);
            Assert.Empty(difference.Created.Components);
            Assert.Empty(difference.Removed.Components);
        }
        else
        {
            Assert.Empty(difference.ChangedComponents);
            Assert.Equal(renamed, Assert.Single(difference.Created.Components));
            Assert.Equal(original, Assert.Single(difference.Removed.Components));
        }
    }

    [Fact]
    public void A_suppressed_status_requires_a_suppressed_component_and_reuses_the_native_observation()
    {
        const string suppressedToken = "AQ==";
        const string otherToken = "Ag==";
        int enumerations = 0, semanticCalls = 0;
        var suppressed = StandIn.Create<Component2>((nameof(Component2.GetSuppression2), _ =>
            (int)swComponentSuppressionState_e.swComponentSuppressed));
        var resolved = StandIn.Create<Component2>((nameof(Component2.GetSuppression2), _ =>
            (int)swComponentSuppressionState_e.swComponentFullyResolved));
        object[] native = [suppressed, resolved];
        var assembly = StandIn.Create<AssemblyDoc>(
            (nameof(AssemblyDoc.GetComponents), _ => { enumerations++; return native; }),
            (nameof(AssemblyDoc.GetComponentCount), _ => native.Length));
        var extension = StandIn.Create<ModelDocExtension>(
            (nameof(ModelDocExtension.GetObjectByPersistReference3), args =>
            {
                args[1] = (int)swPersistReferencedObjectStates_e.swPersistReferencedObject_Suppressed;
                return resolved; // Status, rather than a non-null or misleading API object, governs fallback.
            }),
            (nameof(ModelDocExtension.GetPersistReference3), args =>
                Convert.FromBase64String(ReferenceEquals(args[0], suppressed) ? suppressedToken : otherToken)),
            (nameof(ModelDocExtension.IsSamePersistentID), _ =>
            {
                semanticCalls++;
                return (int)swObjectEquality.swObjectNotSame;
            }));
        using var reads = new AssemblyReads();
        var index = AgentAssemblySnapshot.SuppressedOccurrences(assembly, extension, reads);
        for (int i = 0; i < 5; i++)
            Assert.Same(suppressed, AgentAssemblySnapshot.ResolveOccurrence(assembly, extension, suppressedToken, reads, index.Find));
        Assert.Equal(1, enumerations);
        Assert.Equal(0, semanticCalls);
        Assert.Null(AgentAssemblySnapshot.ResolveOccurrence(assembly, extension, otherToken, reads, index.Find));
        Assert.Null(AgentAssemblySnapshot.ResolveOccurrence(assembly, extension, otherToken, reads, index.Find));
        Assert.Equal(1, semanticCalls);
    }

    [Fact]
    public void A_raw_exact_suppressed_token_still_refuses_a_differently_encoded_semantic_alias()
    {
        var extension = StandIn.Create<ModelDocExtension>(
            (nameof(ModelDocExtension.IsSamePersistentID), _ => (int)swObjectEquality.swObjectSame));
        var index = new OccurrenceIdentityIndex<string>(extension, [("AQ==", "exact"), ("Ag==", "alias")]);

        Assert.Throws<IOException>(() => index.Find("AQ=="));
    }

    [Fact]
    public void Final_snapshot_failure_is_deferred_and_preserves_the_snippet_failure()
    {
        var failures = new AssemblyScopeFailure();
        var native = new IOException("unreadable final snapshot");
        Assert.Same(native, Assert.Throws<IOException>(() => failures.Check(() => throw native)));
        failures.Check(() => { });
        Assert.Same(native, Assert.Throws<AssemblyVerificationException>(() => failures.RequireClean()).InnerException);

        var body = new InvalidOperationException("snippet failure");
        var unwinding = new AssemblyScopeFailure();
        Exception? original = null;
        Action readExit = () => throw native;
        try
        {
            try { throw body; }
            finally { unwinding.Check(readExit, propagate: original is null); }
        }
        catch (InvalidOperationException error) when (ReferenceEquals(original = error, body)) { }
        var combined = Assert.Throws<AssemblyVerificationException>(() => unwinding.RequireClean(original));
        Assert.Equal(new Exception[] { body, native }, Assert.IsType<AggregateException>(combined.InnerException).InnerExceptions);
        Assert.Contains(body.Message, combined.Message, StringComparison.Ordinal);
        Assert.Contains(native.Message, combined.Message, StringComparison.Ordinal);
        Assert.Same(body, Assert.Throws<InvalidOperationException>(() => new AssemblyScopeFailure().RequireClean(body)));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void Live_assembly_edit_refuses_lightweight_regardless_of_cam(int suppression, bool blocked)
    {
        var occurrence = new AssemblyOccurrence("token", "Part-1", @"C:\fixture\Part.sldprt", "Default", suppression,
            false, false, null, null);
        var reason = AgentAssemblyEditPreflight.LightweightBlocker(new("Default", [occurrence], [], []));
        if (blocked)
            Assert.Contains("Resolve lightweight occurrences", reason, StringComparison.Ordinal);
        else
            Assert.Null(reason);
    }

    [Theory]
    [InlineData("\"D1@Sketch1@Inserted-2@Assembly.Assembly\" = 0.03", true)]
    [InlineData("\"D1@Sketch1@inserted<2>@Assembly.Assembly\" = 0.03", true)]
    [InlineData("\"D1@Sketch1@Inserted-20@Assembly.Assembly\" = 0.03", false)]
    [InlineData("\"D1@AngleMate\" = 0.03", false)]
    [InlineData("\"Inserted-2\" = \"LocalVariable\"", false)]
    public void Assembly_cleanup_protects_occurrences_used_in_equations(string equation, bool referenced)
    {
        var state = new AgentAssemblySnapshot("Default", [], [], [new(equation, false, null)]);
        Assert.Equal(referenced, AgentAssemblyEditCleanup.EquationReferences(state, "Inserted-2"));
    }

    [Fact]
    public void Partial_snapshot_retains_verified_created_occurrences_when_mate_identity_is_unreadable()
    {
        var failure = new IOException("unreadable mate witness");
        var extension = StandIn.Create<ModelDocExtension>(
            (nameof(ModelDocExtension.GetObjectByPersistReference3), _ => throw failure));
        var model = StandIn.Create<ModelDoc2>(("get_Extension", _ => extension));
        var mate = new AssemblyMate("AQ==", "Mate", "MateCoincident", false, 0, false, [], []);
        var occurrence = new AssemblyOccurrence("Ag==", "Part-1", @"C:\fixture\Part.sldprt", "Default", 2,
            false, false, null, false);
        var observations = new AssemblyObjectObservations();
        observations.Components.Add(occurrence);
        observations.Mates.Add(mate);
        var errors = new List<Exception>();

        var created = observations.CreatedSince(model, new("Default", [], [mate], []), 0, errors.Add);

        Assert.Same(occurrence, Assert.Single(created.Components));
        Assert.Empty(created.Mates);
        Assert.Same(failure, Assert.Single(errors));
    }

    [Fact]
    public void Detached_native_sink_releases_its_managed_callback()
    {
        int calls = 0;
        var sink = new AssemblyRebuildStaSink(_ => ++calls);
        Assert.Equal(1, sink.RegenPostNotify2(null));
        sink.Deactivate();
        Assert.Equal(0, sink.RegenPostNotify2(null));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(1, true, true)]
    [InlineData(1, false, false)]
    [InlineData(2, true, false)]
    [InlineData(3, true, false)]
    [InlineData(4, true, true)]
    [InlineData(4, false, false)]
    public void The_cam_checkpoint_block_is_specific_to_lightweight_occurrences_in_a_cam_process(
        int suppression, bool loadedCam, bool blocksCopy)
    {
        var occurrence = new AssemblyOccurrence("token", "Part-1", @"C:\fixture\Part.sldprt", "Default", suppression,
            false, false, null, null);
        var baseline = new AgentAssemblySnapshot("Default", [occurrence], [], []);
        int probes = 0;
        var reason = AgentAssemblyCheckpoint.LightweightCamBlocker(baseline, () =>
        {
            probes++;
            return loadedCam;
        });
        Assert.Equal(suppression is 1 or 4 ? 1 : 0, probes);
        Assert.Equal(blocksCopy, reason is not null);
        if (blocksCopy)
            Assert.Contains("prompt to discard CAM data", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cwaddinu.dll", "CAMWorks", true)]
    [InlineData("CWAddinU.DLL", "CAMWorks", true)]
    [InlineData("CAMWORKSu.dll", "CAMWorks", false)]
    [InlineData("cwaddinu.dll", "Unrelated", false)]
    public void The_loaded_module_guard_identifies_the_actual_CAMWorks_application_dll(string module, string product, bool expected) =>
        Assert.Equal(expected, AgentAssemblyCheckpoint.IsCamModule(module, () => product));

    [Fact]
    public void A_candidate_cam_module_requires_readable_product_metadata()
    {
        Assert.Throws<IOException>(() => AgentAssemblyCheckpoint.IsCamModule("cwaddinu.dll", () => null));
        Assert.Throws<UnauthorizedAccessException>(() => AgentAssemblyCheckpoint.IsCamModule("cwaddinu.dll",
            () => throw new UnauthorizedAccessException()));
        Assert.False(AgentAssemblyCheckpoint.IsCamModule("unrelated.dll", () => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData("match", true)]
    [InlineData("foreign owner", false)]
    [InlineData("foreign member", false)]
    [InlineData("foreign directory", false)]
    [InlineData("changed suffix", false)]
    [InlineData("changed configuration", false)]
    [InlineData("changed geometry", false)]
    [InlineData("ambiguous final name", false)]
    public void A_virtual_checkpoint_rewrites_only_a_verified_owner_qualification(string scenario, bool matches)
    {
        const string originalName = "Member^Drive-1";
        var part = new AssemblyOccurrence("token", originalName, @"C:\temp\swx123\VC~~\Drive\Member^Drive.sldprt", "Default", 2,
            false, true, new double[16], false);
        var original = new AgentAssemblySnapshot("Default", [part], [], []);
        string owner = scenario == "foreign owner" ? "Unrelated" : "Checkpoint";
        string member = scenario == "foreign member" ? "Different" : "Member";
        string ordinal = scenario == "changed suffix" ? "2" : "1";
        string name = $"{member}^{owner}-{ordinal}";
        var candidate = part with
        {
            Name = name,
            Path = scenario == "foreign directory" ? $@"C:\temp\swx999\VC~~\789\{member}^{owner}.sldprt" :
                $@"C:\temp\swx123\VC~~\789\{member}^{owner}.sldprt",
            Configuration = scenario == "changed configuration" ? "Other" : "Default",
        };
        var copy = original with
        {
            Components = scenario == "ambiguous final name"
                ? [part with { Virtual = false }, candidate] : [candidate],
        };
        var content = new AssemblyVirtualCheckpoint.PartContent("native shape", 1);
        var sourceParts = new Dictionary<string, AssemblyVirtualCheckpoint.PartContent> { [originalName] = content };
        var copyParts = new Dictionary<string, AssemblyVirtualCheckpoint.PartContent>
        {
            [name] = scenario == "changed geometry" ? content with { BodyCount = 2 } : content,
        };

        if (!matches)
        {
            Assert.Throws<IOException>(() => AssemblyVirtualCheckpoint.NormalizeCopy(
                original, copy, "Drive", "Checkpoint", @"C:\temp\swx123\VC~~", sourceParts, copyParts));
            return;
        }

        var normalized = AssemblyVirtualCheckpoint.NormalizeCopy(original, copy, "Drive", "Checkpoint", @"C:\temp\swx123\VC~~", sourceParts, copyParts);
        Assert.True(original.EquivalentCopy(normalized.Snapshot, AgentAssemblySnapshot.DefaultTolerance));

        string[] features = [$"Reference:{name}:False", $"RefPlane:{name}:False", $"Reference:Other{name}:False"];
        var rewritten = AssemblyVirtualCheckpoint.NormalizeReferenceFeatures(features, normalized.ReferenceNames);
        Assert.Equal("Reference:Member^Drive-1:False", rewritten[0]);
        Assert.Equal(features[1], rewritten[1]);
        Assert.Equal(features[2], rewritten[2]);
    }

    [Theory]
    [InlineData("canonical")]
    [InlineData("different")]
    public void A_reopened_virtual_part_with_different_raw_content_requires_an_explicit_comparison(string copyContent)
    {
        const string root = @"C:\temp\swx123\VC~~";
        var original = new AssemblyOccurrence("token", "Member^Drive-1", Path.Combine(root, "Drive", "Member^Drive.sldprt"),
            "Default", 2, false, true, new double[16], false);
        var reopened = original with { Name = "Member^Checkpoint-1", Path = Path.Combine(root, "789", "Member^Checkpoint.sldprt") };
        var baseline = new AgentAssemblySnapshot("Default", [original], [], []);
        var copy = baseline with { Components = [reopened] };
        var sourceParts = new Dictionary<string, AssemblyVirtualCheckpoint.PartContent>
        {
            [original.Name] = new("canonical", 1, new("first raw read", null)),
        };
        var copyParts = new Dictionary<string, AssemblyVirtualCheckpoint.PartContent>
        {
            [reopened.Name] = new(copyContent, 1, new("second raw read", null)),
        };
        var compared = 0;

        Assert.Throws<IOException>(() => AssemblyVirtualCheckpoint.NormalizeCopy(
            baseline, copy, "Drive", "Checkpoint", root, sourceParts, copyParts));
        var result = AssemblyVirtualCheckpoint.NormalizeCopy(
            baseline, copy, "Drive", "Checkpoint", root, sourceParts, copyParts, (source, observed) =>
            {
                Assert.Equal(original, source);
                Assert.Equal(reopened, observed);
                compared++;
            });

        Assert.Equal(1, compared);
        Assert.True(baseline.EquivalentCopy(result.Snapshot, AgentAssemblySnapshot.DefaultTolerance));

        copyParts[reopened.Name] = new("different", 0);
        Assert.Throws<IOException>(() => AssemblyVirtualCheckpoint.NormalizeCopy(
            baseline, copy, "Drive", "Checkpoint", root, sourceParts, copyParts,
            (_, _) => throw new InvalidOperationException("Body count changes must fail before comparing content.")));
    }

    [Fact]
    public void A_virtual_owner_rewrite_does_not_mask_a_changed_native_mate_endpoint_token()
    {
        var part = new AssemblyOccurrence("token", "Member^Drive-1", @"C:\temp\swx123\VC~~\Drive\Member^Drive.sldprt", "Default", 2,
            false, true, new double[16], false);
        var mate = new AssemblyMate("mate", "Angle", "MatePlanarAngleDim", false, 0, false, [0.4],
            [new(part.Name, "native", 1, "component-plane:exact"), new("", "assembly", 1, "assembly-plane:Front Plane")],
            NativeType: 6, Alignment: 0, Definition: "definition");
        var source = new AgentAssemblySnapshot("Default", [part], [mate], []);
        var copiedPart = part with { Name = "Member^Checkpoint-1", Path = @"C:\temp\swx123\VC~~\789\Member^Checkpoint.sldprt" };
        var copiedEndpoint = mate.Endpoints[0] with { Component = copiedPart.Name };
        var copied = source with
        {
            Components = [copiedPart],
            Mates = [mate with { Endpoints = [copiedEndpoint, mate.Endpoints[1]] }],
        };
        var content = new AssemblyVirtualCheckpoint.PartContent("native shape", 1);
        var sourceParts = new Dictionary<string, AssemblyVirtualCheckpoint.PartContent> { [part.Name] = content };
        var copyParts = new Dictionary<string, AssemblyVirtualCheckpoint.PartContent> { [copiedPart.Name] = content };

        Assert.True(source.EquivalentCopy(AssemblyVirtualCheckpoint.NormalizeCopy(source, copied, "Drive", "Checkpoint", @"C:\temp\swx123\VC~~",
            sourceParts, copyParts).Snapshot, AgentAssemblySnapshot.DefaultTolerance));

        var reboundEndpoint = copiedEndpoint with { PortableEntity = "component-plane:other" };
        var rebound = copied with { Mates = [mate with { Endpoints = [reboundEndpoint, mate.Endpoints[1]] }] };
        Assert.False(source.EquivalentCopy(AssemblyVirtualCheckpoint.NormalizeCopy(source, rebound, "Drive", "Checkpoint", @"C:\temp\swx123\VC~~",
            sourceParts, copyParts).Snapshot, AgentAssemblySnapshot.DefaultTolerance));
    }

    [Fact]
    public void Embedded_copy_rejects_the_same_native_model_and_same_count_noncoincident_geometry()
    {
        var bodyCopy = StandIn.Create<Body2>(
            (nameof(Body2.GetFaceCount), _ => 6),
            (nameof(Body2.GetEdgeCount), _ => 12),
            (nameof(Body2.GetVertexCount), _ => 8),
            (nameof(Body2.GetCoincidenceTransform2), args => { args[1] = null; return false; }));
        var body = StandIn.Create<Body2>((nameof(Body2.Copy), _ => bodyCopy));
        object[] solid = [body];
        var part = StandIn.Create<PartDoc>((nameof(PartDoc.GetBodies2), args =>
            (int)args[0]! == (int)swBodyType_e.swSolidBody ? solid : Array.Empty<object>()));
        using var source = new AssemblyVirtualCheckpoint.EmbeddedChildren();
        using var copy = new AssemblyVirtualCheckpoint.EmbeddedChildren();
        var originalIdentity = Guid.NewGuid();
        var names = new Dictionary<string, string> { ["copy"] = "original" };
        source.Children.Add("original", new(originalIdentity, part, LiveStepGeometry.Capture(part)));
        copy.Children.Add("copy", new(originalIdentity, part, null));
        Assert.Throws<IOException>(() => AssemblyVirtualCheckpoint.VerifyChildren(source, copy, names, independentCopy: true));

        copy.Children["copy"] = new(Guid.NewGuid(), part, null);
        Assert.Throws<IOException>(() => AssemblyVirtualCheckpoint.VerifyChildren(source, copy, names, independentCopy: true));
    }

    [Fact]
    public void A_virtual_copy_mismatch_records_both_native_names_and_lifetime_states()
    {
        var tracked = new AssemblyOccurrence("token", "Insert^Drive-1", @"C:\source\Insert^Drive.sldprt", "Default", 0,
            false, true, null, null);
        var source = new AgentAssemblySnapshot("Default", [tracked], [], []);
        var copy = source with
        {
            Components = [tracked with
            {
                Name = "Insert^Checkpoint-1", Path = @"C:\copy\Insert^Checkpoint.sldprt",
                Suppression = 2, DocumentDirty = false, Transform = new double[16],
            }],
        };
        var diagnostic = source.DescribeCopyDifference(copy, AgentAssemblySnapshot.DefaultTolerance);
        Assert.False(source.EquivalentCopy(copy, AgentAssemblySnapshot.DefaultTolerance));
        Assert.Contains("Insert^Drive-1", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Insert^Checkpoint-1", diagnostic, StringComparison.Ordinal);
        Assert.Contains("suppression 0, loaded False, virtual True", diagnostic, StringComparison.Ordinal);
        Assert.Contains("suppression 2, loaded True, virtual True", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void A_checkpoint_source_mismatch_names_occurrence_state_and_token_with_bounded_output()
    {
        var before = new AssemblyOccurrence("token", "Tracked-1", @"C:\fixture\Part.sldprt", "Default", 0,
            false, false, null, null);
        var after = before with { Suppression = 2, DocumentDirty = false, Transform = new double[16] };
        AssemblyOccurrence[] removed = [.. Enumerable.Range(0, 100).Select(index => before with { Name = "Removed-" + index })];
        var delta = new AssemblyDifference(new([], []), new(removed, []), [new(before, after)], [], [], true);
        var diagnostic = AgentAssemblyCheckpoint.DescribeSourceDifference(delta);
        Assert.Contains("removed occurrences (100)", diagnostic, StringComparison.Ordinal);
        Assert.Contains("'Tracked-1' token", diagnostic, StringComparison.Ordinal);
        Assert.Contains("suppression 0 to 2, loaded False to True, transform availability", diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain("Removed-4", diagnostic, StringComparison.Ordinal);
        Assert.Contains("equations", diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true, 32)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, null, 0)]
    public void Checkpoint_needs_regen_is_limited_to_an_observed_dirty_child_on_the_opted_in_route(
        bool allowed, bool? childDirty, int expected)
    {
        var child = new AssemblyOccurrence("component", "Part-1", @"C:\fixture\Part.sldprt", "Default", 2,
            false, false, null, childDirty);
        var baseline = new AgentAssemblySnapshot("Default", [child], [], []);
        Assert.Equal(expected, AgentAssemblyCheckpoint.PermittedOpenWarnings(baseline, allowed));
    }

    [Fact]
    public void Cleanup_does_not_remove_from_unverified_feature_or_configuration_graphs()
    {
        var baseline = new AgentAssemblySnapshot("Default", [], [], [], Features: [],
            EquationSettings: new(true, true, 0, "", false), Configurations: ["Default"]);
        Assert.Null(AgentAssemblyEditCleanup.CleanupGraphBlocker(baseline));
        var lightweight = new AssemblyOccurrence("token", "Part-1", @"C:\fixture\Part.sldprt", "Default", 1,
            false, false, new double[16], null);
        Assert.Contains("lightweight", AgentAssemblyEditCleanup.CleanupGraphBlocker(
            baseline with { Components = [lightweight] }), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("configuration", AgentAssemblyEditCleanup.CleanupGraphBlocker(
            baseline with { Configurations = ["Default", "Another"] }), StringComparison.Ordinal);
        Assert.Contains("features", AgentAssemblyEditCleanup.CleanupGraphBlocker(
            baseline with { Features = [new("", "Pattern", "LocalLPattern", false, 0, false, [])] }), StringComparison.Ordinal);
        Assert.Contains("mate", AgentAssemblyEditCleanup.CleanupGraphBlocker(
            baseline with { Mates = [new("id", "Mate", "Mate", false, 0, false, [], [])] }), StringComparison.Ordinal);
        Assert.Throws<IOException>(() => AgentAssemblySnapshot.ReadNativeArray("unexpected native shape", "mate graph"));
    }

    [Fact]
    public void Ordinary_feature_and_equation_settings_are_part_of_copy_equivalence()
    {
        var plane = new AssemblyFeature("", "Plane", "RefPlane", false, 0, false, [], "[1,0,0]");
        var settings = new AssemblyEquationSettings(true, true, 0, "", false);
        var baseline = new AgentAssemblySnapshot("Default", [], [], [], Features: [plane], EquationSettings: settings);
        Assert.True(baseline.EquivalentCopy(baseline with { Features = [plane with { Dimensions = [] }] }, 1e-9));
        Assert.False(baseline.EquivalentCopy(baseline with { Features = [plane with { Name = "Renamed" }] }, 1e-9));
        Assert.False(baseline.EquivalentCopy(baseline with { Features = [plane with { StructuralDefinition = "[0,1,0]" }] }, 1e-9));
        Assert.False(baseline.EquivalentCopy(baseline with { Features = [plane, new("", "Sketch1", "ProfileFeature", false, 0, false, [])] }, 1e-9));
        Assert.False(baseline.EquivalentCopy(baseline with { EquationSettings = settings with { AutomaticSolveOrder = false } }, 1e-9));
    }

    [Fact]
    public void Template_notes_and_light_features_require_a_native_witness()
    {
        var notes = new AssemblyFeature("/Annotations", "Notes", "NotesAreaFtrFolder", false, 0, false, []);
        var light = new AssemblyFeature("/Lights and Cameras", "Ambient", "AmbientLight", false, 0, false, []);
        var assembly = new AgentAssemblySnapshot("Default", [], [], [], Features: [notes, light],
            EquationSettings: new(true, true, 0, "", false), Configurations: ["Default"]);
        Assert.Contains("NotesAreaFtrFolder", assembly.VerifiedStructureBlocker(), StringComparison.Ordinal);
        Assert.Contains("AmbientLight", assembly.VerifiedStructureBlocker(), StringComparison.Ordinal);
        Assert.NotNull(AgentAssemblyEditCleanup.CleanupGraphBlocker(assembly));

        notes = notes with { StructuralDefinition = "native-empty-notes-marker" };
        light = light with { StructuralDefinition = "{\"intensity\":0.7,\"enabledInRender\":false}" };
        assembly = assembly with { Features = [notes, light] };
        Assert.Null(assembly.VerifiedStructureBlocker());
        Assert.Null(AgentAssemblyEditCleanup.CleanupGraphBlocker(assembly));
        Assert.NotNull(AgentAssemblyEditCleanup.CleanupGraphBlocker(assembly with
        {
            Features = [notes, light, new("", "Sketch1", "ProfileFeature", false, 0, false, [], "[]")],
        }));
        Assert.False(assembly.EquivalentCopy(assembly with
        {
            Features = [notes, light with { StructuralDefinition = "{\"intensity\":0.9}" }],
        }, 1e-9));
        Assert.False(assembly.EquivalentCopy(assembly with
        {
            Features = [notes, light with { StructuralDefinition = "{\"intensity\":0.7,\"enabledInRender\":true}" }],
        }, 1e-9));
    }

    [Fact]
    public void An_inactive_configuration_still_changes_the_structural_scope()
    {
        var source = new AgentAssemblySnapshot("Default", [], [], [], Features: [],
            EquationSettings: new(true, true, 0, "", false), Configurations: ["Default"]);
        var after = source with { Configurations = ["Default", "NewConfig"] };
        Assert.False(source.SameConfigurations(after));
        Assert.NotNull(after.VerifiedStructureBlocker());
        var difference = new AssemblyDifference(new([], []), new([], []), [], [], [], false, ConfigurationsChanged: true);
        Assert.False(difference.IsEmpty);
    }

    [Fact]
    public void Assembly_references_are_admitted_only_by_document_and_kind()
    {
        const string token = "AwQF";
        const string origin = "document:source";
        var component = AssemblyObjectReference.Encode(origin, "component", token);
        Assert.Equal(token, AssemblyObjectReference.Decode(component, origin, "component"));
        Assert.Throws<ArgumentException>(() => AssemblyObjectReference.Decode(component, "document:another", "component"));
        Assert.Throws<ArgumentException>(() => AssemblyObjectReference.Decode(component, origin, "mate"));
        Assert.Throws<ArgumentException>(() => AssemblyObjectReference.Decode(token, origin, "component"));
        Assert.Throws<ArgumentException>(() => AssemblyObjectReference.Decode(
            AssemblyObjectReference.Encode(origin, "component", " " + token), origin, "component"));
    }

    [Fact]
    public void Cleanup_must_keep_objects_when_the_original_worker_epoch_is_unavailable()
    {
        AgentAssemblyEditCleanup.RequireOriginalEpoch("original", "original");
        Assert.Throws<IOException>(() => AgentAssemblyEditCleanup.RequireOriginalEpoch("original", "replacement"));
        Assert.Throws<IOException>(() => AgentAssemblyEditCleanup.RequireOriginalEpoch(null, null));
    }

    [Fact]
    public void Suppressing_a_mated_component_says_what_happened_to_the_assembly()
    {
        var message = Said(end: "Pin-1").Message;

        Assert.StartsWith("The edit ran and was not undone: 'Pin-1' is now suppressed", message, StringComparison.Ordinal);
        Assert.Contains("checked again and are unchanged", message, StringComparison.Ordinal);
        Assert.Contains("active document was not restored", message, StringComparison.Ordinal);
        Assert.Contains("unsuppress 'Pin-1' in SolidWorks by hand", message, StringComparison.Ordinal);
        Assert.Contains("close the assembly without saving", message, StringComparison.Ordinal);
        Assert.Contains("The checked copy from before the edit is 'copy'.", message, StringComparison.Ordinal);
        Assert.DoesNotContain("discards the unsaved changes", message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unresolved_end_of_another_component_is_not_said_to_be_cured_by_unsuppressing()
    {
        var message = Said(end: "Base-1").Message;

        Assert.Contains("That end belongs to 'Base-1'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("unsuppress", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_changed_copy_or_file_and_unsaved_parts_withdraw_the_claims_about_them()
    {
        var changed = Said(end: "Pin-1", verify: () => throw new IOException("The saved file changed."), copy: false, file: false).Message;
        Assert.Contains("failed as well: The saved file changed.", changed, StringComparison.Ordinal);
        Assert.Contains("do not rely on it", changed, StringComparison.Ordinal);
        Assert.DoesNotContain("return to its saved file", changed, StringComparison.Ordinal);

        var unsaved = Said(end: "Pin-1", dirtyPart: true).Message;
        Assert.DoesNotContain("close the assembly without saving", unsaved, StringComparison.Ordinal);
        Assert.Contains("'Base-1'), so save those first", unsaved, StringComparison.Ordinal);
    }

    [Fact]
    public void A_copied_part_is_not_one_to_save_first()
    {
        const int suppressed = (int)swComponentSuppressionState_e.swComponentSuppressed;
        const int resolved = (int)swComponentSuppressionState_e.swComponentFullyResolved;
        AssemblyOccurrence Item(int state, bool? dirty) =>
            new("Pin-1", "Pin-1", @"C:\work\Pin.sldprt", "Default", state, false, false, null, dirty);

        var said = AgentWriteAct.SuppressedFailure(new UnresolvedMateEndpointException("Coincident1", "Pin-1"),
            [Item(resolved, dirty: true)], [Item(suppressed, dirty: null)], () => { }, () => true, () => true, "copy", false,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Pin-1"] = "pin-copy" });

        Assert.DoesNotContain("save those first", said!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, 0, false, false, 0, true)]
    [InlineData(false, 0, true, true, 0, true)]
    [InlineData(false, 0, true, false, 0, false)]
    [InlineData(true, 0, false, false, 0, false)]
    [InlineData(false, 1, false, false, 0, false)]
    [InlineData(false, 0, false, false, 2, false)]
    public void Only_a_windowless_part_with_no_loaded_occurrence_left_may_have_been_unloaded(bool visible, int picks, bool dirty,
        bool copied, int suppression, bool expected)
    {
        const string part = @"C:\work\Pin.sldprt";

        Assert.Equal(expected, AgentWriteAct.MayHaveUnloaded(!visible, picks, dirty, copied, part, [part], [(part, suppression)]));
        // Deleted or replaced, the part has no occurrence at all; a document that was never a component is not the edit's to close.
        Assert.Equal(expected || suppression != 0 && !visible && picks == 0 && (!dirty || copied),
            AgentWriteAct.MayHaveUnloaded(!visible, picks, dirty, copied, part, [part], []));
        Assert.False(AgentWriteAct.MayHaveUnloaded(!visible, picks, dirty, copied, part, [], []));
    }

    // Experiment 3b: suppressing the only occurrence of a part without a window closes it and drops its unsaved changes. The
    // snippet names no way to reach a part's document, yet the part must be copied before it runs.
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void A_changed_part_without_a_window_is_copied_whatever_the_snippet_names(bool visible, bool reaches, bool copied)
    {
        const int resolved = (int)swComponentSuppressionState_e.swComponentFullyResolved;
        AssemblyOccurrence[] components =
        [
            new("Pin-1", "Pin-1", @"C:\work\Pin.sldprt", "Default", resolved, false, false, null, true),
            new("Sub-1/Washer-1", "Washer-1", @"C:\work\Clean.sldprt", "Default", resolved, false, false, null, false),
        ];
        AgentDocumentState[] inventory =
        [
            new("document:pin", @"C:\work\Pin.sldprt", "Pin", "Default", true, 5, 1, visible),
            new("document:clean", @"C:\work\Clean.sldprt", "Clean", "Default", false, 5, 1, false),
        ];

        var (copies, unlisted) = AgentAssemblyEditPreflight.ComponentCopies(components, inventory,
            reference => reference == "document:clean" || !visible, [@"C:\work\Pin.sldprt"], reaches, unloads: true);

        Assert.Empty(unlisted);
        string[] expected = copied ? ["document:pin"] : [];
        Assert.Equal(expected, copies.Select(document => document.DocumentRef));
    }

    [Fact]
    public void A_changed_part_that_cannot_be_listed_is_named()
    {
        AssemblyOccurrence[] components =
            [new("Pin-1", "Pin-1", @"C:\work\Pin.sldprt", "Default", 2, false, false, null, true)];

        var (listed, unlisted) = AgentAssemblyEditPreflight.ComponentCopies(components, [], _ => true, [], reaches: false, unloads: true);

        Assert.Empty(listed);
        Assert.Equal([@"C:\work\Pin.sldprt"], unlisted);
    }

    // A base part loaded only through a reference is no component, and is closed with the component that loads it.
    [Fact]
    public void A_changed_windowless_document_the_components_load_is_copied_unless_nothing_can_unload()
    {
        AgentDocumentState[] inventory = [new("document:base", @"C:\work\Base.sldprt", "Base", "Default", true, 5, 1, true)];

        string[] loaded = [@"C:\work\Base.sldprt"];

        Assert.Single(AgentAssemblyEditPreflight.ComponentCopies([], inventory, _ => true, loaded, reaches: false, unloads: true).Listed);
        Assert.Empty(AgentAssemblyEditPreflight.ComponentCopies([], inventory, _ => true, loaded, reaches: false, unloads: false).Listed);
        Assert.Empty(AgentAssemblyEditPreflight.ComponentCopies([], inventory, _ => false, loaded, reaches: false, unloads: true).Listed);
        // Another assembly's part, which this edit cannot close.
        Assert.Empty(AgentAssemblyEditPreflight.ComponentCopies([], inventory, _ => true, [], reaches: false, unloads: true).Listed);
    }

    [Fact]
    public void What_the_components_load_can_be_unloaded_with_them()
    {
        var found = AgentWriteAct.Unloadable([@"C:\work\Derived.sldprt"],
        [
            (@"C:\work\Derived.sldprt", [@"C:\work\Base.sldprt"]),
            (@"C:\work\Base.sldprt", [@"C:\work\Deeper.sldprt"]),
            (@"C:\work\Other.sldprt", [@"C:\work\Unrelated.sldprt"]),
        ]);

        Assert.Equal([@"C:\work\Base.sldprt", @"C:\work\Deeper.sldprt", @"C:\work\Derived.sldprt"], found.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_failure_that_dropped_changes_says_so_under_the_code_it_had()
    {
        var plain = new IOException("The snippet failed.");
        var carrying = new IOException("The snippet failed.");
        carrying.Data[AgentWriteAct.DroppedChangesKey] = "Dropped.";

        var before = JobRunner.ClassifyControlledWriteFailure(plain, cancelled: false, lost: false, ChangeBoundary.Acting,
            AgentWriteActRequest.Tool, classifySaveSetFailure: false);
        var after = JobRunner.ClassifyControlledWriteFailure(carrying, cancelled: false, lost: false, ChangeBoundary.Acting,
            AgentWriteActRequest.Tool, classifySaveSetFailure: false);

        Assert.Equal(before.Code, after.Code);
        Assert.Equal(before.Message + " Dropped.", after.Message);
    }

    [Fact]
    public void Another_failure_keeps_its_own_message()
    {
        Assert.Null(AgentWriteAct.SuppressedFailure(new IOException("other"), [], [], () => { }, () => true, () => true, "copy", false));
        Assert.Null(AgentWriteAct.SuppressedFailure(new UnresolvedMateEndpointException("Coincident1", null), [], [], () => { },
            () => true, () => true, "copy", false));
    }

    private static AssemblyVerificationException Said(string end, Action? verify = null, bool copy = true, bool file = true,
        bool dirtyPart = false)
    {
        const int suppressed = (int)swComponentSuppressionState_e.swComponentSuppressed;
        const int resolved = (int)swComponentSuppressionState_e.swComponentFullyResolved;
        AssemblyOccurrence Item(string name, int state, bool? dirty = false) =>
            new(name, name, @"C:\work\" + name + ".sldprt", "Default", state, false, false, null, dirty);

        var said = AgentWriteAct.SuppressedFailure(new UnresolvedMateEndpointException("Coincident1", end),
            [Item("Pin-1", resolved), Item("Pin-2", suppressed, null), Item("Base-1", resolved, dirtyPart)],
            [Item("Pin-1", suppressed, null), Item("Pin-2", suppressed, null), Item("Base-1", resolved, dirtyPart)],
            verify ?? (() => { }), () => copy, () => file, "copy", dirtyBefore: false);
        Assert.NotNull(said);
        return said;
    }
}
