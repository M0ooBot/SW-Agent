using System.Globalization;
using System.Text.Json.Serialization;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SwAgent.Core.Ipc;
using SwAgent.Host.Documents;
using SwAgent.Internal;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

internal static partial class CreatedPartWrite
{
    private static readonly (int Depth, string Kind)[] EmptyAssemblyFeatures =
    [
        (0, "CommentsFolder"), (0, "FavoriteFolder"), (0, "HistoryFolder"), (0, "SelectionSetFolder"),
        (0, "SensorFolder"), (0, "LiveSectionFolder"), (0, "DocsFolder"), (0, "DetailCabinet"),
        (1, "NotesAreaFtrFolder"), (1, "NotesAreaFtrFolder"), (0, "EnvFolder"),
        (1, "AmbientLight"), (1, "DirectionLight"), (1, "DirectionLight"), (1, "DirectionLight"),
        (0, "InkMarkupFolder"), (0, "EqnFolder"), (0, "RefPlane"), (0, "RefPlane"), (0, "RefPlane"),
        (0, "OriginProfileFeature"), (0, "MateGroup"),
    ];

    private static readonly (int Depth, string Kind)[] EmptyPartFeatures =
    [
        (0, "CommentsFolder"), (0, "FavoriteFolder"), (0, "HistoryFolder"), (0, "SelectionSetFolder"),
        (0, "SensorFolder"), (0, "DocsFolder"), (0, "DetailCabinet"),
        (1, "NotesAreaFtrFolder"), (1, "NotesAreaFtrFolder"), (0, "SurfaceBodyFolder"), (0, "SolidBodyFolder"),
        (0, "EnvFolder"), (1, "AmbientLight"), (1, "DirectionLight"), (1, "DirectionLight"), (1, "DirectionLight"),
        (0, "InkMarkupFolder"), (0, "EqnFolder"), (0, "MaterialFolder"),
        (0, "RefPlane"), (0, "RefPlane"), (0, "RefPlane"), (0, "OriginProfileFeature"),
    ];

    private static readonly (int Depth, string Kind)[] EmptyDrawingFeatures =
    [
        (0, "CommentsFolder"), (0, "BlockFolder"), (0, "DocsFolder"), (0, "DetailCabinet"),
        (0, "InkMarkupFolder"), (0, "MarkupCommentFolder"), (0, "DrSheet"),
        (1, "RefPlane"), (1, "ProfileFeature"), (1, "DetailFolder"),
    ];

    // Read the content without opening or changing the actual configured template.
    private static T InspectDefaultTemplate<T>(ISldWorks app, CreatedDocumentType type, string template, WriteFileState expected,
        OutputDirectory directory, HiddenDoc<ModelDoc2> hidden, Func<ModelDoc2, T> read, CancellationToken cancel)
    {
        using var parent = OutputDirectory.Pin(Path.GetDirectoryName(template)!, FileObjectIdentity.ReadDirectory(Path.GetDirectoryName(template)!));
        using var configured = parent.OpenForBackup(Path.GetFileName(template));
        if (State(configured) != expected)
            throw new IOException("The exact configured template changed before independent inspection.");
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
            return read(model);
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
        DrawingTemplateFields? drawingFields = null;
        var content = model is PartDoc ? Sample(model, cancel).Content : SampleCreatedType(model, cancel, out drawingFields);
        return new(content, features.ToArray(), hasAnnotations, formatPath, formatState, drawingFields);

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

    private static string ReadQualifiedTemplateContent(ModelDoc2 model, CreatedPartWriteScope scope, CancellationToken cancel)
    {
        var kind = scope.DocumentKind;
        if (ComObjects.AsStrings(model.GetConfigurationNames()) is not [var configuration])
            throw new IOException($"The configured {kind} template must contain one configuration.");
        if (scope.QualifiedPart ? model is not PartDoc part || !string.IsNullOrEmpty(part.GetMaterialPropertyName2(configuration, out _)) :
            model is not AssemblyDoc assembly || assembly.GetComponentCount(false) != 0)
            throw new IOException($"The configured {kind} template contains unsupported native content.");
        var template = InspectTemplateContent(model, cancel);
        var expectedFeatures = scope.QualifiedPart ? EmptyPartFeatures : EmptyAssemblyFeatures;
        if (template.HasAnnotations || !template.Features.Select(feature => (feature.Depth, feature.Kind)).SequenceEqual(expectedFeatures))
            throw new IOException($"The configured {kind} template contains annotations or unsupported features.");

        var extension = model.Extension;
        var equationManager = model.GetEquationMgr();
        try
        {
            var attachments = extension.GetAttachmentCount();
            var embedded = extension.GetOLEObjectCount((int)swOleObjectOptions_e.swOleObjectOptions_GetAll);
            var equations = equationManager?.GetCount();
            var designTable = extension.HasDesignTable();
            if (attachments != 0 || embedded != 0 || equations != 0 || designTable)
                throw new IOException($"The configured {kind} template needs unsupported metadata verification (attachments {attachments}, embedded objects {embedded}, equations {equations?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}, design table present {designTable}).");
        }
        finally
        {
            ComObjects.Release(equationManager);
            ComObjects.Release(extension);
        }

        var referencePlanes = template.Features.Where(feature => feature.Kind == "RefPlane").ToArray();
        if (referencePlanes.Select(feature => feature.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != referencePlanes.Length)
            throw new IOException($"The configured {kind} template's reference plane names are ambiguous.");
        var planes = referencePlanes.Select(feature =>
        {
            var item = model is PartDoc partModel ? partModel.FeatureByName(feature.Name) : ((AssemblyDoc)model).FeatureByName(feature.Name);
            object? details = null;
            MathTransform? transform = null;
            try
            {
                if (item is not Feature plane || (details = plane.GetSpecificFeature2()) is not RefPlane reference ||
                    (transform = reference.Transform)?.ArrayData is not double[] { Length: 16 } coordinates ||
                    !coordinates.All(double.IsFinite))
                    throw new IOException($"The configured {kind} template's reference planes could not be measured.");
                return coordinates;
            }
            finally
            {
                ComObjects.Release(transform);
                ComObjects.Release(details);
                ComObjects.Release(item);
            }
        }).ToArray();
        if (model.GetUnits() is not short[] { Length: > 0 } units)
            throw new IOException($"The configured {kind} template's units could not be measured.");
        if (scope.QualifiedPart)
        {
            var metadata = LivePartState.ReadDocumentMetadata((PartDoc)model, model);
            return Hash(new { template, configuration, planes, metadata });
        }
        return Hash(new { template, configuration, planes, units });
    }

    private static QualifiedTemplateSnapshot ReadQualifiedTemplate(ModelDoc2 model, CreatedPartWriteScope scope, CancellationToken cancel)
    {
        if (!scope.QualifiedDrawing)
            return new(ReadQualifiedTemplateContent(model, scope, cancel), null);
        var template = InspectTemplateContent(model, cancel);
        if (template.HasAnnotations || template.FormatPath != "*.drt" || template.FormatState is not null ||
            !template.Features.Select(feature => (feature.Depth, feature.Kind)).SequenceEqual(EmptyDrawingFeatures))
            throw new IOException("The configured drawing needs a blank sheet without annotations or external sheet formats.");
        var paper = ReadDrawingPaper(template.DrawingFields);
        var drawing = (DrawingDoc)model;
        object? activeSheet = null, firstView = null;
        ModelDocExtension? extension = null;
        try
        {
            activeSheet = drawing.GetCurrentSheet();
            firstView = drawing.GetFirstView();
            if (activeSheet is not Sheet sheet || firstView is not View sheetView)
                throw new IOException("The configured drawing sheet or its view is unavailable.");
            extension = model.Extension;
            if (extension.GetAttachmentCount() != 0 ||
                extension.GetOLEObjectCount((int)swOleObjectOptions_e.swOleObjectOptions_GetAll) != 0)
                throw new IOException("The drawing template contains attachments or embedded objects.");
            RequireBlankSketch(sheet.GetTemplateSketch());
            RequireBlankSketch(sheetView.GetSketch());
            var massLengthUnit = extension.GetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitsMassPropLength,
                (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);
            if (!Enum.IsDefined((swLengthUnit_e)massLengthUnit))
                throw new IOException("The drawing's mass and section length unit could not be measured.");
            var massLengthProperty = ReadDrawingMassLengthProperty(extension);
            if (massLengthProperty.Listed)
                throw new IOException("The drawing declares the reserved native mass length property as a custom property.");
            return new(Hash(new { template, FormatName = sheet.GetSheetFormatName(), sheet.SheetFormatVisible, massLengthUnit, massLengthProperty }), paper);
        }
        finally
        {
            ComObjects.Release(extension);
            ComObjects.Release(firstView);
            ComObjects.Release(activeSheet);
        }

        static void RequireBlankSketch(object? modelSketch)
        {
            try
            {
                if (modelSketch is null)
                    return;
                if (modelSketch is not Sketch sketch || HasItems(sketch.GetSketchSegments()) ||
                    HasItems(sketch.GetSketchPoints2()) || HasItems(sketch.GetSketchBlockInstances()) ||
                    HasItems(sketch.GetSketchTextSegments()))
                    throw new IOException("The drawing template contains unsupported sheet sketch geometry or text.");
            }
            finally { ComObjects.Release(modelSketch); }
        }

        static bool HasItems(object? value)
        {
            var items = ComObjects.AsArray(value);
            foreach (var item in items)
                ComObjects.Release(item);
            return items.Length != 0;
        }
    }

    private static DrawingUnitProperty ReadDrawingMassLengthProperty(ModelDocExtension extension)
    {
        const string name = "SW_UnitsMassPropLength";
        var manager = extension.get_CustomPropertyManager("");
        try
        {
            if (manager is null)
                throw new IOException("The exact drawing property manager is unavailable.");
            var names = ComObjects.AsStrings(manager.GetNames());
            var status = (swCustomInfoGetResult_e)manager.Get6(name, true, out var raw, out var evaluated, out _, out var linked);
            if (names.Length != manager.Count || !Enum.IsDefined(status))
                throw new IOException("The exact drawing units property could not be read.");
            return new(names.Contains(name, StringComparer.Ordinal), status != swCustomInfoGetResult_e.swCustomInfoGetResult_NotPresent,
                raw, evaluated, linked);
        }
        finally { ComObjects.Release(manager); }
    }

    private static bool AllowsMeasuredDrawingCopyNotice(ModelDoc2 model)
    {
        var extension = model.Extension;
        try
        {
            return extension.GetUserPreferenceInteger((int)swUserPreferenceIntegerValue_e.swUnitsMassPropLength,
                       (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified) == (int)swLengthUnit_e.swMM &&
                ReadDrawingMassLengthProperty(extension) is
                    { Listed: false, Found: false, Raw: null or "", Evaluated: null or "", Linked: false };
        }
        finally { ComObjects.Release(extension); }
    }

    private sealed record DrawingUnitProperty(bool Listed, bool Found, string? Raw, string? Evaluated, bool Linked);
    private sealed record QualifiedTemplateSnapshot(string Content, CreatedDrawingPaper? Paper);

    private sealed record TemplateFeature(int Depth, string Name, string Kind);

    private sealed record TemplateInspection(string Content, TemplateFeature[] Features, bool HasAnnotations,
        string? FormatPath, WriteFileState? FormatState,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DrawingTemplateFields? DrawingFields)
    {
        internal bool Matches(TemplateInspection other) => Content == other.Content && HasAnnotations == other.HasAnnotations &&
            FormatPath == other.FormatPath && FormatState == other.FormatState &&
            Features.SequenceEqual(other.Features);
    }
}
