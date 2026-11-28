using System.Text.Json.Nodes;
using SolidWorks.Interop.sldworks;
using SwAgent.Host.Query;
using SwAgent.Host.Tests.Query;
using SwAgent.Host.Tests.Support;
using Xunit;

namespace SwAgent.Host.Tests;

public sealed class KitFaceTests
{
    private const string Part = @"C:\Work\gear.sldprt";

    [Theory]
    [InlineData(270, true, true)]
    [InlineData(360, true, false)]
    [InlineData(360, false, false)]
    public void A_query_measures_cylinder_trim_face_sense_and_planar_offset(double degrees, bool opposite, bool flat)
    {
        var cylinder = Cylinder(degrees, opposite);
        var first = flat ? Flat(cylinder) : cylinder;
        var read = Read("""
            var axis = new FaceAxis(new PointMetres(0, 0, 0.005), new Direction3(0, 0, -2));
            return Faces(@"C:\Work\gear.sldprt",
                new FaceQuery(FaceSurfaceTypes.Cylindrical | FaceSurfaceTypes.Planar, axis,
                    MaxAxisDistanceMetres: 0.005, MaxAxisAngleDegrees: 0.01));
            """, Body(first));

        Assert.Equal(Part, read["Path"]!.GetValue<string>());
        Assert.Equal("Measured", read["Configuration"]!.GetValue<string>());
        Assert.Equal(flat ? 2L : 1L, read["TotalFaceCount"]!.GetValue<long>());
        var body = Assert.Single(read["Bodies"]!.AsArray())!;
        var result = Assert.Single(body["Cylinders"]!.AsArray())!;
        Assert.Equal(0.005, Value(result, "RadiusMetres"), 12);
        Assert.Equal(1, Value(result["AxisDirection"]!, "Z"), 12);
        Assert.Equal(degrees, Value(result, "AngularExtentDegrees"), 10);
        Assert.Equal(0.01, Value(result, "AxialLengthMetres"), 12);
        Assert.Equal(0.004, Value(result, "AreaSquareMetres"), 12);
        Assert.Equal(opposite, result["Concave"]!.GetValue<bool>());
        Assert.Equal(0, Value(result, "AxisOffsetMetres"), 12);
        Assert.Equal(0, Value(result, "AxisAngleDegrees"), 12);
        if (flat)
        {
            var plane = Assert.Single(body["Planes"]!.AsArray())!;
            Assert.Equal(-1, Value(plane["Normal"]!, "X"), 12);
            Assert.Equal(-0.003, Value(plane, "SignedDistanceMetres"), 12);
            Assert.Equal(0.003, Value(plane, "AxisDistanceMetres"), 12);
            Assert.Equal(0.01, Value(plane["MaxMetres"]!, "Z"), 12);
        }
        else
        {
            Assert.Empty(body["Planes"]!.AsArray());
        }
    }

    [Fact]
    public void Other_faces_and_body_rows_share_a_single_budget()
    {
        var other = StandIn.Create<Surface>(("Identity", _ => 4004));
        var face = StandIn.Create<Face2>(("GetSurface", _ => other), ("GetNextFace", _ => null));
        var body = Body(face);
        var read = Read("""Faces(@"C:\Work\gear.sldprt", new FaceQuery(FaceSurfaceTypes.Other))""",
            Enumerable.Repeat(body, 501).ToArray());

        Assert.Equal(501, read["SolidBodyCount"]!.GetValue<int>());
        Assert.Equal(501L, read["TotalFaceCount"]!.GetValue<long>());
        Assert.True(read["Truncated"]!.GetValue<bool>());
        var bodies = read["Bodies"]!.AsArray();
        Assert.Equal(500, bodies.Count);
        var count = Assert.Single(bodies[^1]!["OtherSurfaces"]!.AsArray())!;
        Assert.Equal(4004, count["SurfaceIdentity"]!.GetValue<int>());
        Assert.Equal(1, count["Count"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(double.NaN, 1)]
    [InlineData(1, double.PositiveInfinity)]
    public void Invalid_axes_are_rejected_before_looking_up_a_document(double x, double z)
    {
        var query = new FaceQuery(Axis: new FaceAxis(new PointMetres(0, 0, 0), new Direction3(x, 0, z)));
        Assert.ThrowsAny<ArgumentException>(() => Kit.Read.Faces(Part, query));
    }

    private static double Value(JsonNode fields, string name) => fields[name]!.GetValue<double>();

    private static JsonNode Read(string code, params Body2[] bodies)
    {
        var active = StandIn.Create<Configuration>(("get_Name", _ => "Measured"));
        var manager = StandIn.Create<ConfigurationManager>(("get_ActiveConfiguration", _ => active));
        var doc = StandIn.Create<IPartModel>(
            ("GetPathName", _ => Part),
            ("GetType", _ => 1),
            ("get_Visible", _ => true),
            ("get_ConfigurationManager", _ => manager),
            ("GetBodies2", _ => bodies));
        var app = StandIn.Create<ISldWorks>(("GetDocuments", _ => new object[] { doc }));
        var runtime = new StandInRuntime(app);
        using var compiled = Queries.Compile(code);
        Assert.True(compiled.Succeeded, compiled.Error?.Message);
        return compiled.Query.Execute(runtime, result =>
            QueryResultWalker.ToJson(result, runtime.Caller, TestContext.Current.CancellationToken))!;
    }

    private static Body2 Body(Face2 face) => StandIn.Create<Body2>(("GetFirstFace", _ => face));

    private static Face2 Cylinder(double degrees, bool opposite)
    {
        const double radius = 0.005;
        var surface = StandIn.Create<Surface>(
            ("Identity", _ => 4002),
            ("get_CylinderParams", _ => new double[] { 0, 0, 0, 0, 0, 2, radius }),
            ("Evaluate", args =>
            {
                var u = (double)args[0]!;
                var v = (double)args[1]! * 0.5;
                var x = Math.Cos(u);
                var y = Math.Sin(u);
                return (int)args[2]! == 1
                    ? new double[] { radius * x, radius * y, v, -radius * y, radius * x, 0, x, y, 0 }
                    : new double[] { radius * x, radius * y, v, x, y, 0 };
            }));
        return StandIn.Create<Face2>(
            ("GetSurface", _ => surface),
            ("GetNextFace", _ => null),
            ("GetArea", _ => 0.004),
            ("FaceInSurfaceSense", _ => opposite),
            ("GetUVBounds", _ => new double[] { 2, 2 + degrees * Math.PI / 180, 0, 0.02 }));
    }

    private static Face2 Flat(Face2 next)
    {
        var surface = StandIn.Create<Surface>(
            ("Identity", _ => 4001),
            ("get_PlaneParams", _ => new double[] { 2, 0, 0, 0.003, 0, 0 }));
        return StandIn.Create<Face2>(
            ("GetSurface", _ => surface),
            ("GetNextFace", _ => next),
            ("GetArea", _ => 0.00008),
            ("FaceInSurfaceSense", _ => true),
            ("GetBox", _ => new double[] { 0.003, -0.004, 0, 0.003, 0.004, 0.01 }));
    }

    // SolidWorks' part implements both interfaces. The proxy supplies only the members the read uses.
    public interface IPartModel : ModelDoc2, PartDoc;
}
