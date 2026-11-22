using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Host.Verification;
using SwAgent.Internal;

namespace SwAgent.Host.Jobs;

internal static partial class CreatedPartWrite
{
    private sealed record CreatedDocumentType(string Kind, int Type, string TemplateExtension, string NativeExtension)
    {
        internal static CreatedDocumentType Read(string? kind) => kind switch
        {
            "part" => new(kind, (int)swDocumentTypes_e.swDocPART, ".PRTDOT", ".SLDPRT"),
            "assembly" => new(kind, (int)swDocumentTypes_e.swDocASSEMBLY, ".ASMDOT", ".SLDASM"),
            "drawing" => new(kind, (int)swDocumentTypes_e.swDocDRAWING, ".DRWDOT", ".SLDDRW"),
            _ => throw new ArgumentException("Choose a part, assembly or drawing document type."),
        };
    }

    private static string SampleCreatedType(ModelDoc2 model, CancellationToken cancel) =>
        SampleCreatedType(model, cancel, out _);

    private static string SampleCreatedType(ModelDoc2 model, CancellationToken cancel, out DrawingTemplateFields? drawingFields)
    {
        drawingFields = null;
        var standard = ReadModelState.Capture(model, true, cancel);
        var ext = model.Extension;
        try
        {
            if (ext.ListExternalFileReferencesCount() != 0 ||
                ComObjects.AsStrings(ext.GetDependencies(false, false, false, true, false)).Length != 0)
                throw new IOException("The fixture has external references.");
        }
        finally { ComObjects.Release(ext); }

        if (model is AssemblyDoc assembly && assembly.GetComponentCount(false) == 0)
            return Hash(new { standard.Configuration, standard.Content, Configurations = ComObjects.AsStrings(model.GetConfigurationNames()) });
        if (model is not DrawingDoc drawing || ComObjects.AsStrings(drawing.GetSheetNames()) is not [var sheetName])
            throw new IOException("Use an empty assembly or a drawing with one sheet.");
        var sheet = drawing.GetCurrentSheet() as Sheet;
        var sheetView = drawing.GetFirstView() as View;
        object? next = null;
        try
        {
            if (sheet is null || sheetView is null || (next = sheetView.GetNextView()) is not null)
                throw new IOException("Drawing recovery rehearsal requires a single sheet without model views.");
            var format = sheet.GetTemplateName();
            var formatState = !string.IsNullOrEmpty(format) && Path.IsPathFullyQualified(format)
                ? LivePartWritePreflight.ReadFile(format) : null;
            var properties = sheet.GetProperties2();
            drawingFields = new(Hash(standard.Content), sheetName, format, formatState, properties);
            return Hash(new { standard.Content, Sheet = sheetName, Format = format, FormatState = formatState, Properties = properties });
        }
        finally
        {
            ComObjects.Release(next);
            ComObjects.Release(sheetView);
            ComObjects.Release(sheet);
        }
    }

    private sealed record DrawingTemplateFields(string ModelContentSha256, string Sheet, string? Format,
        WriteFileState? FormatState, object? SheetProperties);

    private static CreatedDrawingPaper ReadDrawingPaper(DrawingTemplateFields? fields)
    {
        if (fields?.SheetProperties is not double[] { Length: 8 } values ||
            !values.All(double.IsFinite) || values[0] != Math.Truncate(values[0]) ||
            values[0] < 0 || values[0] > int.MaxValue || !Enum.IsDefined((swDwgPaperSizes_e)(int)values[0]) ||
            values[5] <= 0 || values[6] <= 0)
            throw new IOException("The exact drawing paper size or dimensions could not be measured.");
        return new(fields.Sheet, (int)values[0], values[5], values[6]);
    }
}
