using System.Text.Json;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Host.Jobs;
using SwAgent.Host.Tests.Support;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/12: the mate ends read with one table per source document give the same snapshot with fewer calls.</summary>
public sealed class MateSourceTableTests
{
    public interface IPartModel : ModelDoc2, PartDoc;

    public interface IAssemblyModel : ModelDoc2, AssemblyDoc;

    [Fact]
    public void Both_readers_give_the_same_fingerprint_for_plane_origin_and_face_ends_of_two_occurrences()
    {
        var fixture = new Fixture();

#if DEBUG
        var searches = AgentAssemblySnapshot.FaceListSearches;
#endif
        var (old, oldWalks) = fixture.Read(CheaperRead.None);
#if DEBUG
        Assert.Equal(1, AgentAssemblySnapshot.FaceListSearches - searches);
#endif
        var (table, tableWalks) = fixture.Read(CheaperRead.MateTable);

        Assert.Equal(JsonSerializer.Serialize(old, AgentWritePreflight.Wire), JsonSerializer.Serialize(table, AgentWritePreflight.Wire));
        Assert.Equal(old.Fingerprint(), table.Fingerprint());
        Assert.Equal(["component-plane:", "assembly-plane:Top"], old.Mates[0].Endpoints.Select(end =>
            end.PortableEntity!.StartsWith("component-plane:", StringComparison.Ordinal) ? "component-plane:" : end.PortableEntity));
        Assert.Contains(old.Mates.SelectMany(mate => mate.Endpoints), end => end.PortableEntity!.StartsWith("component-origin:", StringComparison.Ordinal));
        Assert.Contains(old.Mates.SelectMany(mate => mate.Endpoints), end => end.PortableEntity!.StartsWith("component-entity:", StringComparison.Ordinal));
        // Three plane ends and one origin end of the part walked it once each; the table walks it once for the read.
        Assert.Equal(4, oldWalks);
        Assert.Equal(1, tableWalks);
    }

    [Theory]
    [InlineData("plane")]
    [InlineData("value")]
    public void A_changed_mate_is_still_seen(string change)
    {
        var fixture = new Fixture();
        var before = fixture.Read(CheaperRead.MateTable).Snapshot.Fingerprint();

        if (change == "plane")
            fixture.MateFirstToFrontPlane();
        else
            fixture.Value = 0.011;

        Assert.NotEqual(before, fixture.Read(CheaperRead.MateTable).Snapshot.Fingerprint());
    }

    [Theory]
    [InlineData((int)CheaperRead.None)]
    [InlineData((int)CheaperRead.MateTable)]
    public void A_plane_that_maps_to_two_source_planes_is_refused_by_both_readers(int reader)
    {
        var fixture = new Fixture { AmbiguousPlanes = true };

        var refused = Assert.Throws<IOException>(() => fixture.Read((CheaperRead)reader));

        Assert.Equal("A mate datum plane maps to multiple source features.", refused.Message);
    }

    private sealed class Fixture
    {
        private readonly Dictionary<object, byte> _tokens = new(ReferenceEqualityComparer.Instance);
        private readonly IAssemblyModel _assembly;
        private readonly Feature _sourceFront, _sourceTop;
        private readonly Dictionary<(int, Feature), Feature> _mapped = [];
        private int _walks;
        private Feature _firstEnd;

        internal double Value { get; set; } = 0.01;

        internal bool AmbiguousPlanes { get; init; }

        internal void MateFirstToFrontPlane() => _firstEnd = _mapped[(0, _sourceFront)];

        internal (AgentAssemblySnapshot Snapshot, int Walks) Read(CheaperRead reader)
        {
            using var use = CheaperReads.Use(reader);
            _walks = 0;
            return (AgentAssemblySnapshot.Read(_assembly, CancellationToken.None), _walks);
        }

        internal Fixture()
        {
            var configuration = StandIn.Create<Configuration>(("get_Name", _ => "Default"));
            var properties = StandIn.Create<CustomPropertyManager>(("GetNames", _ => null), ("get_Count", _ => 0));
            var originPoint = StandIn.Create<SketchPoint>();
            var originSketch = StandIn.Create<Sketch>(("GetSketchPoints2", _ => new object[] { originPoint }));
            var origin = Feature("Origin", "OriginProfileFeature", () => null, ("GetSpecificFeature2", _ => originSketch));
            _sourceTop = Plane("Top", () => origin);
            _sourceFront = Plane("Front", () => _sourceTop);
            var face = StandIn.Create<Face2>();
            var body = StandIn.Create<Body2>(("GetFaces", _ => new object[] { face }), ("GetFaceCount", _ => 1));
            var partExtension = Extension(("GetCorrespondingEntity2", _ => null), ("GetCorresponding2", _ => null));
            var part = StandIn.Create<IPartModel>(("GetPathName", _ => @"C:\fixture\part.sldprt"), ("GetSaveFlag", _ => false),
                ("get_Extension", _ => partExtension), ("GetActiveConfiguration", _ => configuration),
                ("GetBodies2", _ => new object[] { body }), ("FirstFeature", _ =>
                {
                    _walks++;
                    return _sourceFront;
                }));
            // The part's own tokens: only its features have one, so a face end has to be found among the faces.
            _tokens[_sourceFront] = 1;
            _tokens[_sourceTop] = 2;
            _tokens[origin] = 3;
            _tokens[face] = 4;

            var components = new List<Component2>();
            var points = new SketchPoint[2];
            var faces = new Face2[2];
            for (var index = 0; index < 2; index++)
            {
                var occurrence = index;
                _mapped[(index, _sourceFront)] = Plane("Front", () => null);
                _mapped[(index, _sourceTop)] = Plane("Top", () => null);
                points[index] = StandIn.Create<SketchPoint>();
                faces[index] = StandIn.Create<Face2>();
                _tokens[_mapped[(index, _sourceFront)]] = (byte)(10 + index);
                _tokens[_mapped[(index, _sourceTop)]] = (byte)(20 + index);
                _tokens[points[index]] = (byte)(30 + index);
                _tokens[faces[index]] = (byte)(40 + index);
                var component = StandIn.Create<Component2>(("GetSuppression2", _ => 2), ("get_Transform2", _ => Transform()),
                    ("GetModelDoc2", _ => part), ("GetPathName", _ => @"C:\fixture\part.sldprt"), ("get_IsVirtual", _ => false),
                    ("get_Name2", _ => "part-" + (occurrence + 1)), ("get_ReferencedConfiguration", _ => "Default"), ("IsFixed", _ => false),
                    ("GetCorresponding", args => args[0] is Feature source && _mapped.TryGetValue((occurrence,
                            AmbiguousPlanes && ReferenceEquals(source, _sourceFront) ? _sourceTop : source), out var mapped)
                        ? mapped : ReferenceEquals(args[0], originPoint) ? points[occurrence] : null),
                    ("GetCorrespondingEntity", args => ReferenceEquals(args[0], face) ? faces[occurrence] : null));
                _tokens[component] = (byte)(50 + index);
                components.Add(component);
            }

            Feature mateGroup = null!;
            var frame = StandIn.Create<RefPlane>(("get_Transform", _ => Transform()));
            var assemblyPlane = Feature("Top", "RefPlane", () => mateGroup, ("GetSpecificFeature2", _ => frame),
                ("GetErrorCode2", args => { args[0] = false; return 0; }), ("IsSuppressed", _ => false),
                ("GetFirstDisplayDimension", _ => null), ("GetFirstSubFeature", _ => null));
            _tokens[assemblyPlane] = 60;
            _firstEnd = _mapped[(0, _sourceTop)];
            const int plane = (int)swSelectType_e.swSelDATUMPLANES;
            var mates = new[]
            {
                Mate("Coincident1", 70, (components[0], () => _firstEnd, plane), (null, () => assemblyPlane, plane)),
                Mate("Coincident2", 71, (components[1], () => _mapped[(1, _sourceFront)], plane),
                    (components[0], () => _mapped[(0, _sourceFront)], plane)),
                Mate("Coincident3", 72, (components[1], () => points[1], (int)swSelectType_e.swSelEXTSKETCHPOINTS),
                    (components[0], () => faces[0], (int)swSelectType_e.swSelFACES)),
            };
            Feature? Next(int index) => index < mates.Length ? mates[index](() => Next(index + 1)) : null;
            mateGroup = StandIn.Create<Feature>(("GetTypeName2", _ => "MateGroup"), ("GetFirstSubFeature", _ => Next(0)),
                ("GetNextFeature", _ => null));
            var assemblyExtension = Extension(("get_CustomPropertyManager", _ => properties));
            var equations = StandIn.Create<EquationMgr>(("GetCount", _ => 0), ("GetDisabledEquationCount", _ => 0),
                ("get_AutomaticRebuild", _ => true), ("get_AutomaticSolveOrder", _ => true),
                ("get_AngularEquationUnits", _ => 0), ("get_FilePath", _ => ""), ("get_LinkToFile", _ => false));
            _assembly = StandIn.Create<IAssemblyModel>(("GetActiveConfiguration", _ => configuration), ("get_Extension", _ => assemblyExtension),
                ("GetComponents", _ => components.Cast<object>().ToArray()), ("GetComponentCount", _ => components.Count),
                ("GetLightSourceCount", _ => 0), ("FirstFeature", _ => assemblyPlane), ("GetEquationMgr", _ => equations),
                ("GetConfigurationNames", _ => OneConfiguration), ("GetConfigurationCount", _ => 1), ("GetTitle", _ => "Assem1"));
        }

        private static readonly string[] OneConfiguration = ["Default"];

        private static MathTransform Transform() => StandIn.Create<MathTransform>(("get_ArrayData",
            _ => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 }));

        // One token registry for both documents, as far as these reads can tell them apart.
        private ModelDocExtension Extension(params (string, Func<object?[], object?>)[] more) =>
            StandIn.Create<ModelDocExtension>([.. more,
                ("GetPersistReference3", args => _tokens.TryGetValue(args[0]!, out var token) ? new[] { token } : null),
                ("IsSamePersistentID", args => (int)(((byte[])args[0]!).SequenceEqual((byte[])args[1]!)
                    ? swObjectEquality.swObjectSame : swObjectEquality.swObjectNotSame)),
                ("GetObjectByPersistReference3", args =>
                {
                    args[1] = 0;
                    var id = ((byte[])args[0]!)[0];
                    return _tokens.First(pair => pair.Value == id).Key;
                })]);

        private static Feature Feature(string name, string type, Func<Feature?> next, params (string, Func<object?[], object?>)[] more) =>
            StandIn.Create<Feature>([.. more, ("get_Name", _ => name), ("GetTypeName2", _ => type), ("GetNextFeature", _ => next())]);

        private static Feature Plane(string name, Func<Feature?> next) =>
            Feature(name, "RefPlane", next, ("GetSpecificFeature2", _ => StandIn.Create<RefPlane>()));

        private Func<Func<Feature?>, Feature> Mate(string name, byte token,
            params (Component2? Owner, Func<object> Reference, int Type)[] ends) => next =>
        {
            var entities = ends.Select(end => StandIn.Create<MateEntity2>(("get_ReferenceComponent", _ => end.Owner),
                ("get_Reference", _ => end.Reference()), ("get_ReferenceType2", _ => end.Type))).ToArray();
            var mate = StandIn.Create<Mate2>(("GetMateEntityCount", _ => entities.Length), ("MateEntity", args => entities[(int)args[0]!]),
                ("get_Type", _ => (int)swMateType_e.swMateCOINCIDENT), ("get_Alignment", _ => 0), ("get_CanBeFlipped", _ => false));
            var dimension = StandIn.Create<Dimension>(("get_SystemValue", _ => Value));
            var display = StandIn.Create<DisplayDimension>(("GetDimension2", _ => dimension));
            var feature = StandIn.Create<Feature>(("get_Name", _ => name), ("GetTypeName2", _ => "MateCoincident"),
                ("GetSpecificFeature2", _ => mate), ("GetDefinition", _ => null), ("IsSuppressed", _ => false),
                ("GetErrorCode2", args => { args[0] = false; return 0; }), ("GetFirstDisplayDimension", _ => display),
                ("GetNextDisplayDimension", _ => null), ("GetNextSubFeature", _ => next()));
            _tokens[feature] = token;
            return feature;
        };
    }
}
