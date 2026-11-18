namespace SwAgent.Internal;

/// <summary>
/// Document types: from a file extension, and to and from SolidWorks' <c>swDocumentTypes_e</c>
/// values (SW File Manager's <c>SwFileTypes</c>, moved here so Kit and the worker share it).
/// </summary>
internal static class DocTypes
{
    /// <summary><c>swDocNONE</c>.</summary>
    public const int SwNone = 0;

    /// <summary><c>swDocPART</c>.</summary>
    public const int SwPart = 1;

    /// <summary><c>swDocASSEMBLY</c>.</summary>
    public const int SwAssembly = 2;

    /// <summary><c>swDocDRAWING</c>.</summary>
    public const int SwDrawing = 3;

    /// <summary>The three document types SolidWorks keeps a visibility default for.</summary>
    public static IReadOnlyList<int> SolidWorksTypes { get; } = [SwPart, SwAssembly, SwDrawing];

    /// <summary>The type a file's extension names (case ignored).</summary>
    /// <param name="path">A file path or name.</param>
    /// <returns>Part, Assembly or Drawing for <c>.sldprt</c>, <c>.sldasm</c>, <c>.slddrw</c>; otherwise Other.</returns>
    public static DocType FromPath(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".sldprt", StringComparison.OrdinalIgnoreCase) ? DocType.Part
            : extension.Equals(".sldasm", StringComparison.OrdinalIgnoreCase) ? DocType.Assembly
            : extension.Equals(".slddrw", StringComparison.OrdinalIgnoreCase) ? DocType.Drawing
            : DocType.Other;
    }

    /// <summary>The <c>swDocumentTypes_e</c> value of a type.</summary>
    /// <param name="type">The type.</param>
    /// <returns>The value; <see cref="SwNone"/> for Other.</returns>
    public static int ToSolidWorks(DocType type) => type switch
    {
        DocType.Part => SwPart,
        DocType.Assembly => SwAssembly,
        DocType.Drawing => SwDrawing,
        _ => SwNone,
    };

    /// <summary>The type of an <c>swDocumentTypes_e</c> value (<c>IModelDoc2.GetType</c>).</summary>
    /// <param name="value">The value.</param>
    /// <returns>The type; Other for anything else.</returns>
    public static DocType FromSolidWorks(int value) => value switch
    {
        SwPart => DocType.Part,
        SwAssembly => DocType.Assembly,
        SwDrawing => DocType.Drawing,
        _ => DocType.Other,
    };
}
