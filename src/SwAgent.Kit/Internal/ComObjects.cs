using System.Runtime.InteropServices;

namespace SwAgent.Internal;

/// <summary>
/// Releases runtime-callable wrappers at once. SolidWorks refuses to close a document any COM
/// client still holds (SW File Manager's <c>HiddenDoc</c>), so Kit and the worker never leave
/// releasing to the garbage collector.
/// </summary>
internal static class ComObjects
{
    /// <summary>
    /// Releases one reference: use it once for each time an object was obtained from a COM call.
    /// Managed objects and null are ignored.
    /// </summary>
    /// <param name="comObject">A COM object, a managed object or null.</param>
    public static void Release(object? comObject)
    {
        if (comObject is null || !Marshal.IsComObject(comObject))
            return;
        try
        {
            Marshal.ReleaseComObject(comObject);
        }
        catch (ArgumentException)
        {
            // not a runtime-callable wrapper after all
        }
        catch (InvalidComObjectException)
        {
            // already released
        }
    }

    /// <summary>
    /// Releases every reference this process holds through the object's wrapper. Only for an
    /// object nothing else in the process still uses (the application object at detach).
    /// </summary>
    /// <param name="comObject">A COM object, a managed object or null.</param>
    public static void ReleaseFinal(object? comObject)
    {
        if (comObject is null || !Marshal.IsComObject(comObject))
            return;
        try
        {
            Marshal.FinalReleaseComObject(comObject);
        }
        catch (ArgumentException)
        {
            // not a runtime-callable wrapper after all
        }
        catch (InvalidComObjectException)
        {
            // already released
        }
    }

    /// <summary>
    /// The elements of a SAFEARRAY the interop hands back as <see cref="object"/>: <c>object[]</c>,
    /// a typed array, or (for <c>GetDocuments</c> with one document open) the bare element.
    /// </summary>
    /// <param name="value">What the call returned.</param>
    /// <returns>The elements; empty for null.</returns>
    public static object?[] AsArray(object? value) => value switch
    {
        null => [],
        object?[] many => many,
        Array typed => typed.Cast<object?>().ToArray(),
        _ => [value],
    };

    /// <summary>A string array the interop hands back as <see cref="object"/> (<c>string[]</c> or <c>object[]</c>).</summary>
    /// <param name="value">What the call returned.</param>
    /// <returns>The strings (null elements as empty); empty for null.</returns>
    public static string[] AsStrings(object? value) => value switch
    {
        null => [],
        string[] strings => strings,
        object?[] objects => Array.ConvertAll(objects, o => o?.ToString() ?? string.Empty),
        string one => [one],
        _ => [],
    };
}
