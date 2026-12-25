namespace SwAgent;

/// <summary>A SolidWorks document type.</summary>
public enum DocType
{
    /// <summary>A part (<c>.sldprt</c>).</summary>
    Part,

    /// <summary>An assembly (<c>.sldasm</c>).</summary>
    Assembly,

    /// <summary>A drawing (<c>.slddrw</c>).</summary>
    Drawing,

    /// <summary>Anything else.</summary>
    Other,
}

/// <summary>How far <see cref="Kit.Read.References"/> follows references.</summary>
public enum Traverse
{
    /// <summary>Only the document's own references.</summary>
    Direct,

    /// <summary>All references, recursively.</summary>
    All,
}

/// <summary>What <see cref="Kit.Read.Model"/> and <see cref="Kit.Docs.ReadModel"/> read; combine to read only what is needed.</summary>
[Flags]
public enum ModelParts
{
    /// <summary>The feature tree.</summary>
    Features = 1,

    /// <summary>The display dimensions of the features in the tree.</summary>
    Dimensions = 2,

    /// <summary>A part's solid and surface bodies.</summary>
    Bodies = 4,

    /// <summary>An assembly's components, at every level.</summary>
    Components = 8,

    /// <summary>Everything that applies to the document.</summary>
    All = Features | Dimensions | Bodies | Components,
}

/// <summary>One dimension, as <see cref="Kit.Read.Model"/> reads it.</summary>
/// <param name="Name">Its full name, as <c>ModelDoc2.Parameter</c> takes it.</param>
/// <param name="Feature">The first feature or sub-feature that shows it (a sketch comes before the feature that consumes it).</param>
/// <param name="Kind"><c>length</c>, <c>angle</c>, <c>count</c> or <c>unknown</c>.</param>
/// <param name="Value">
/// Its value in the active configuration: metres for a length, radians for an angle. Null when it cannot be trusted: SolidWorks
/// gave none, or it read 0 in a document with several configurations, where a configuration with no value of its own reads 0.
/// </param>
public sealed record DimensionInfo(string Name, string Feature, string Kind, double? Value);

/// <summary>One body of a part.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Solid">True for a solid body, false for a surface or other body.</param>
/// <param name="Visible">Whether it is shown.</param>
/// <param name="FaceCount">Its number of faces.</param>
/// <param name="MinMetres">The low corner of its approximate model-axis-aligned box.</param>
/// <param name="MaxMetres">The high corner.</param>
public sealed record BodyInfo(string Name, bool Solid, bool Visible, int FaceCount, PointMetres? MinMetres, PointMetres? MaxMetres);

/// <summary>One component of an assembly.</summary>
/// <param name="Name">Its instance name, with its parents' for a lower level (<c>Name2</c>).</param>
/// <param name="Path">The referenced file; null when SolidWorks gives none.</param>
/// <param name="Configuration">The referenced configuration.</param>
/// <param name="Suppression">
/// <c>suppressed</c>, <c>lightweight</c>, <c>fullyLightweight</c>, <c>resolved</c>, <c>fullyResolved</c> or <c>unknown</c>.
/// </param>
/// <param name="Fixed">Whether it is fixed.</param>
/// <param name="Hidden">Whether it is hidden.</param>
/// <param name="UnreadablePath">What SolidWorks gave as the path when it is not one that can be read; else null.</param>
public sealed record ComponentInfo(string Name, SwPath? Path, string? Configuration, string Suppression, bool Fixed, bool Hidden,
    string? UnreadablePath);

/// <summary>A document read in one pass. Each list is cut at a limit, and reading past it stops where counting would cost calls.</summary>
/// <param name="Path">The document's path; null for a document never saved.</param>
/// <param name="Title">Its title.</param>
/// <param name="Type">Its type.</param>
/// <param name="Configuration">Its active configuration; null for a drawing.</param>
/// <param name="Features">Up to 500 features in tree order; sub-features, such as a mate group's mates, are not listed.</param>
/// <param name="TotalFeatures">The features that matched.</param>
/// <param name="Dimensions">Up to 500 dimensions.</param>
/// <param name="TotalDimensions">The dimensions that matched.</param>
/// <param name="Bodies">Up to 100 bodies, hidden ones included.</param>
/// <param name="TotalBodies">The bodies that matched.</param>
/// <param name="Components">Up to 500 components.</param>
/// <param name="TotalComponents">The components that matched.</param>
/// <param name="Truncated">Whether any list was cut.</param>
/// <param name="PartialTotals">
/// The lists (<c>Features</c>, <c>Dimensions</c>, <c>Bodies</c>, <c>Components</c>) whose total means "at least": reading
/// stopped at the limit.
/// </param>
public sealed record ModelInfo(SwPath? Path, string Title, DocType Type, string? Configuration,
    IReadOnlyList<FeatureInfo> Features, int TotalFeatures, IReadOnlyList<DimensionInfo> Dimensions, int TotalDimensions,
    IReadOnlyList<BodyInfo> Bodies, int TotalBodies, IReadOnlyList<ComponentInfo> Components, int TotalComponents, bool Truncated,
    IReadOnlyList<string> PartialTotals);

/// <summary>An open document.</summary>
/// <param name="Path">Its path; null for a document never saved.</param>
/// <param name="Title">Its title as SolidWorks shows it.</param>
/// <param name="Type">Its type.</param>
/// <param name="Visible">Whether it has a window (false for documents open only as references, or hidden).</param>
/// <param name="Dirty">Whether it has unsaved changes.</param>
/// <param name="ActiveConfiguration">Its active configuration; null for a drawing.</param>
/// <param name="IsActive">Whether it is the active document.</param>
public sealed record DocInfo(SwPath? Path, string Title, DocType Type, bool Visible, bool Dirty, string? ActiveConfiguration, bool IsActive);

/// <summary>A document a file references.</summary>
/// <param name="Path">The referenced file, as recorded or resolved.</param>
/// <param name="Type">Its type, from its extension.</param>
/// <param name="Exists">Whether the file exists.</param>
public sealed record RefInfo(SwPath Path, DocType Type, bool Exists);

/// <summary>A feature in the FeatureManager tree.</summary>
/// <param name="Name">The feature's name.</param>
/// <param name="Type">Its type name (<c>GetTypeName2</c>), for example <c>Extrusion</c>, <c>Cut</c> or <c>RefPlane</c>; where SolidWorks answers <c>ICE</c> (cut-extrudes, and extrudes after the first) it is <c>Cut</c> or <c>Extrusion</c>, from <c>GetTypeName</c>.</param>
/// <param name="Suppressed">Whether it is suppressed in the active configuration.</param>
/// <param name="ErrorCode">Its rebuild error code (<c>GetErrorCode2</c>); 0 when it has none.</param>
/// <param name="Depth">Its folder depth: 0 at the top level, one more inside each folder.</param>
public sealed record FeatureInfo(string Name, string Type, bool Suppressed, int ErrorCode, int Depth);

/// <summary>An entry of SolidWorks' What's Wrong list, as <see cref="Kit.Read.Health"/> reads it.</summary>
/// <param name="Feature">The feature's name.</param>
/// <param name="Type">Its type name (<c>GetTypeName2</c>).</param>
/// <param name="ErrorCode">Its error code (<c>swFeatureError_e</c>).</param>
/// <param name="Warning">True for a warning, false for an error.</param>
public sealed record RebuildIssueInfo(string Feature, string Type, int ErrorCode, bool Warning);

/// <summary>The state an open document is in, as <see cref="Kit.Read.Health"/> reads it.</summary>
/// <param name="Path">Its path; null for a document never saved.</param>
/// <param name="Title">Its title as SolidWorks shows it.</param>
/// <param name="Type">Its type.</param>
/// <param name="Visible">Whether it has a window (false for documents open only as references, or hidden).</param>
/// <param name="InSketchEdit">Whether a sketch of it is being edited (<c>GetActiveSketch2</c>); null for a drawing, which is not asked.</param>
/// <param name="RolledBack">Whether its last feature is below the rollback bar (<c>FeatureByPositionReverse(0).IsRolledBack()</c>); null for a drawing or a document with no feature.</param>
/// <param name="NeedsRebuild">Whether SolidWorks says it needs a rebuild (<c>NeedsRebuild2</c>). A change made in a component's own document does not set it.</param>
/// <param name="RebuildIssues">Its rebuild errors and warnings (What's Wrong).</param>
/// <param name="Problems">What is wrong, in words: in sketch edit, rolled back, rebuild errors (or ones SolidWorks counts but does not list), needs rebuild; empty when nothing is.</param>
public sealed record DocHealthInfo(SwPath? Path, string Title, DocType Type, bool Visible, bool? InSketchEdit, bool? RolledBack, bool NeedsRebuild,
    IReadOnlyList<RebuildIssueInfo> RebuildIssues, IReadOnlyList<string> Problems);

/// <summary>A custom property.</summary>
/// <param name="Name">The property name.</param>
/// <param name="Value">The value as written (an expression may reference other properties or dimensions).</param>
/// <param name="Evaluated">The evaluated value.</param>
/// <param name="Configuration">The configuration it belongs to; null for a file-level property.</param>
public sealed record PropInfo(string Name, string Value, string Evaluated, string? Configuration);

/// <summary>A configuration.</summary>
/// <param name="Name">The configuration name.</param>
/// <param name="IsActive">Whether it is the active configuration.</param>
/// <param name="Parent">The parent configuration of a derived configuration; otherwise null.</param>
public sealed record ConfigInfo(string Name, bool IsActive, string? Parent);

/// <summary>A point in model coordinates, in metres.</summary>
/// <param name="X">The X coordinate in metres.</param>
/// <param name="Y">The Y coordinate in metres.</param>
/// <param name="Z">The Z coordinate in metres.</param>
public sealed record PointMetres(double X, double Y, double Z);

/// <summary>Mass properties of all solid bodies, including hidden bodies.</summary>
/// <param name="Path">The measured part.</param>
/// <param name="Configuration">The active configuration.</param>
/// <param name="MassKg">Mass in kilograms.</param>
/// <param name="VolumeM3">Volume in cubic metres.</param>
/// <param name="CenterOfMassMetres">Center of mass in model coordinates, in metres.</param>
public sealed record MassPropertiesInfo(SwPath Path, string Configuration, double MassKg, double VolumeM3, PointMetres CenterOfMassMetres);

/// <summary>The axis-aligned bounds of all solid bodies, including hidden bodies.</summary>
/// <param name="Path">The measured part.</param>
/// <param name="Configuration">The active configuration.</param>
/// <param name="MinMetres">The minimum XYZ corner in model coordinates, in metres.</param>
/// <param name="MaxMetres">The maximum XYZ corner in model coordinates, in metres.</param>
/// <param name="Approximate">True because SolidWorks returns approximate bounds.</param>
public sealed record BoundingBoxInfo(SwPath Path, string Configuration, PointMetres MinMetres, PointMetres MaxMetres, bool Approximate);
