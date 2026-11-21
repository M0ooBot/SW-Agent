using SolidWorks.Interop.sldworks;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class CreatedPartWrite
{
    // Read the content without opening or changing the actual configured template.
    private static TemplateInspection InspectDefaultTemplate(ISldWorks app, CreatedDocumentType type, string template,
        OutputDirectory directory, HiddenDoc<ModelDoc2> hidden, CancellationToken cancel)
    {
        using var parent = OutputDirectory.Pin(Path.GetDirectoryName(template)!, FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(template)!));
        using var configured = parent.OpenForBackup(Path.GetFileName(template));
        var nativeLeaf = "template-inspection" + type.NativeExtension;
        var exactCopy = Path.Combine(directory.Path, nativeLeaf);
        configured.CopyBackup(exactCopy);
        using var copied = directory.OpenForBackup(nativeLeaf);
        if (copied.State.Identity == configured.State.Identity || copied.State.Length != configured.State.Length ||
            copied.State.Sha256 != configured.State.Sha256 || ClosedPartReferenceGraph.ReadDirect(app, exactCopy).Length != 0)
            throw new IOException("The exact private template bytes or standalone dependency scope could not be verified.");
        var sample = hidden.With(exactCopy, model =>
        {
            if (model.GetType() != type.Type || model.Visible || !model.IsOpenedReadOnly() || model.GetSaveFlag() ||
                !string.Equals(model.GetPathName(), exactCopy, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The native template bytes did not independently open as an exact hidden clean copy.");
            return InspectTemplateContent(model, cancel);
        }, cancel, allowedOpenWarnings: 0);
        if (DefaultTemplate(app, type.Type, type.Kind) != template || LivePartWritePreflight.ReadFile(template) != State(configured))
            throw new IOException("The configured default template changed during independent inspection.");
        return sample;
    }

    private static TemplateInspection InspectTemplateContent(ModelDoc2 model, CancellationToken cancel)
    {
        var features = new List<TemplateFeature>();
        Walk(model.FirstFeature(), depth: 0);

        string? formatPath = null;
        WriteFileState? formatState = null;
        bool hasAnnotations;
        if (model is DrawingDoc drawing)
        {
            object? sheet = null, view = null;
            try
            {
                sheet = drawing.GetCurrentSheet();
                view = drawing.GetFirstView();
                if (sheet is not Sheet currentSheet || view is not View sheetView)
                    throw new IOException("The selected drawing template's sheet and format could not be measured.");
                formatPath = currentSheet.GetTemplateName() ?? string.Empty;
                if (Path.IsPathFullyQualified(formatPath))
                    formatState = LivePartWritePreflight.ReadFile(formatPath);
                hasAnnotations = sheetView.GetAnnotationCount() != 0;
            }
            finally
            {
                ComObjects.Release(view);
                ComObjects.Release(sheet);
            }
        }
        else
        {
            var annotation = model.GetFirstAnnotation2();
            try { hasAnnotations = annotation is not null; }
            finally { ComObjects.Release(annotation); }
        }
        return new(SampleCreatedType(model, cancel), features.ToArray(), hasAnnotations, formatPath, formatState);

        void Walk(object? current, int depth)
        {
            while (current is not null)
            {
                object? next;
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    if (current is not Feature feature || features.Count >= 500 || depth >= 16)
                        throw new IOException("The native template's feature structure could not be inventoried.");
                    features.Add(new(depth, feature.Name, feature.GetTypeName2()));
                    Walk(feature.GetFirstSubFeature(), depth + 1);
                    next = depth == 0 ? feature.GetNextFeature() : feature.GetNextSubFeature();
                }
                finally { ComObjects.Release(current); }
                current = next;
            }
        }
    }

    private sealed record TemplateFeature(int Depth, string Name, string Kind);

    private sealed record TemplateInspection(string Content, TemplateFeature[] Features, bool HasAnnotations,
        string? FormatPath, WriteFileState? FormatState)
    {
        internal bool Matches(TemplateInspection other) => Content == other.Content && HasAnnotations == other.HasAnnotations &&
            FormatPath == other.FormatPath && FormatState == other.FormatState &&
            Features.SequenceEqual(other.Features);
    }
}
