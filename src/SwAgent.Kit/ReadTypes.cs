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
