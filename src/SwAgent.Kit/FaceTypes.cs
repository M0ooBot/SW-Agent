namespace SwAgent;

/// <summary>Surface categories to include in a face query.</summary>
[Flags]
public enum FaceSurfaceTypes
{
    /// <summary>Include planar faces.</summary>
    Planar = 1,

    /// <summary>Include cylindrical faces.</summary>
    Cylindrical = 2,

    /// <summary>Include counts of faces on other surfaces.</summary>
    Other = 4,

    /// <summary>Include all surface categories.</summary>
    All = Planar | Cylindrical | Other,
}

/// <summary>The components of a direction in part coordinates.</summary>
/// <param name="X">The X component.</param>
/// <param name="Y">The Y component.</param>
/// <param name="Z">The Z component.</param>
public sealed record Direction3(double X, double Y, double Z);

/// <summary>An infinite axis in part coordinates.</summary>
/// <param name="OriginMetres">A point on the axis, in metres.</param>
/// <param name="Direction">A finite, nonzero direction, normalized when read.</param>
public sealed record FaceAxis(PointMetres OriginMetres, Direction3 Direction);

/// <summary>Filters face geometry and optionally measures it against a reference axis.</summary>
/// <param name="Surfaces">The surface categories to return.</param>
/// <param name="Axis">The axis used to calculate offsets and angles.</param>
/// <param name="MaxAxisDistanceMetres">Optional maximum distance from the axis for planar and cylindrical faces. Requires an axis.</param>
/// <param name="MaxAxisAngleDegrees">Optional maximum angle from the axis for planar and cylindrical faces, from 0 to 90 degrees. A plane parallel to the axis has angle zero. Requires an axis.</param>
public sealed record FaceQuery(FaceSurfaceTypes Surfaces = FaceSurfaceTypes.All, FaceAxis? Axis = null,
    double? MaxAxisDistanceMetres = null, double? MaxAxisAngleDegrees = null);

/// <summary>The bounded face geometry of a part's active configuration.</summary>
/// <param name="Path">The measured part.</param>
/// <param name="Configuration">The active configuration that was read.</param>
/// <param name="SolidBodyCount">The number of solid bodies, including hidden bodies.</param>
/// <param name="TotalFaceCount">The number of faces matching the query, including faces omitted by the cap.</param>
/// <param name="Truncated">Whether the result reached the 500-face cap and omitted matches.</param>
/// <param name="Bodies">Bodies with returned faces, in SolidWorks order.</param>
public sealed record FaceGeometryInfo(SwPath Path, string Configuration, int SolidBodyCount, long TotalFaceCount,
    bool Truncated, IReadOnlyList<BodyFaceInfo> Bodies);

/// <summary>The returned faces of one solid body, in part coordinates.</summary>
/// <param name="BodyIndex">The body's zero-based index in this part's solid-body list.</param>
/// <param name="Cylinders">The cylindrical faces.</param>
/// <param name="Planes">The planar faces.</param>
/// <param name="OtherSurfaces">Counts of returned faces on each other surface type. These counts share the same cap as planar and cylindrical faces.</param>
public sealed record BodyFaceInfo(int BodyIndex, IReadOnlyList<CylindricalFaceInfo> Cylinders,
    IReadOnlyList<PlanarFaceInfo> Planes, IReadOnlyList<FaceSurfaceCount> OtherSurfaces);

/// <summary>Geometry of a trimmed cylindrical face, in part coordinates.</summary>
/// <param name="RadiusMetres">The cylinder radius.</param>
/// <param name="AxisPointMetres">A point on the cylinder axis.</param>
/// <param name="AxisDirection">The cylinder's unit axis vector.</param>
/// <param name="AngularExtentDegrees">The angle covered by the face's trim bounds, up to 360 degrees.</param>
/// <param name="AxialLengthMetres">The face's range along the axis.</param>
/// <param name="AreaSquareMetres">The trimmed face area in square metres.</param>
/// <param name="Concave">True if the cylinder curves into the solid, as on a bore.</param>
/// <param name="AxisOffsetMetres">The shortest distance between the cylinder's line and the reference line, if supplied.</param>
/// <param name="AxisAngleDegrees">The smaller angle between the undirected cylinder and reference axes, if supplied.</param>
public sealed record CylindricalFaceInfo(double RadiusMetres, PointMetres AxisPointMetres, Direction3 AxisDirection,
    double AngularExtentDegrees, double AxialLengthMetres, double AreaSquareMetres, bool Concave,
    double? AxisOffsetMetres, double? AxisAngleDegrees);

/// <summary>Geometry of a trimmed planar face, in part coordinates.</summary>
/// <param name="Normal">The outward unit normal.</param>
/// <param name="SignedDistanceMetres">The plane's signed distance from the part origin along the outward normal.</param>
/// <param name="AreaSquareMetres">The trimmed face area in square metres.</param>
/// <param name="MinMetres">The minimum corner of SolidWorks' approximate axis-aligned face box.</param>
/// <param name="MaxMetres">The maximum corner of SolidWorks' approximate axis-aligned face box.</param>
/// <param name="AxisDistanceMetres">The shortest distance from the reference line to the supporting plane, if supplied. It is zero when they intersect.</param>
public sealed record PlanarFaceInfo(Direction3 Normal, double SignedDistanceMetres, double AreaSquareMetres,
    PointMetres MinMetres, PointMetres MaxMetres, double? AxisDistanceMetres);

/// <summary>A count of returned faces on one non-planar, non-cylindrical surface type.</summary>
/// <param name="SurfaceIdentity">The SolidWorks <c>ISurface.Identity</c> code.</param>
/// <param name="Count">The number of faces of that type.</param>
public sealed record FaceSurfaceCount(int SurfaceIdentity, int Count);
