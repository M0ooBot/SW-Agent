using System.Text.Json;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>A guarded edit of one driving length on one visible saved part.</summary>
public sealed record LivePartDimensionEdit(string Target, string Dimension, double Metres)
{
    /// <summary>The reviewed snippet body that receives the live part edit grant.</summary>
    public const string Code = """Kit.Docs.EditOpenPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } });""";

    /// <summary>Recognizes only the exact reviewed body and binds its declared scope.</summary>
    public static LivePartDimensionEdit? Bind(JsonElement payload, DocumentWriteInspection inspection)
    {
        var fields = SnippetRequest.Fields(payload);
        if (inspection.Effect != "edits-open-document" ||
            fields.GetValueOrDefault("code").GetString()?.Trim() != Code)
            return null;
        if (inspection.NewDocument is not null || inspection.Targets is not [var target])
            throw new ArgumentException("This edit requires one saved open part.");
        var parameters = fields.GetValueOrDefault("params");
        if (parameters.ValueKind != JsonValueKind.Object ||
            parameters.EnumerateObject().Any(item => item.Name is not ("dimension" or "metres")) ||
            !parameters.TryGetProperty("dimension", out var name) || name.ValueKind != JsonValueKind.String ||
            !parameters.TryGetProperty("metres", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out var metres))
            throw new ArgumentException("Specify params.dimension and params.metres for a live driving length edit.");
        var edit = new LivePartDimensionEdit(target, name.GetString()!, metres);
        edit.Validate();
        return edit;
    }

    /// <summary>Validates the bound parameters on both sides of the worker boundary.</summary>
    public void Validate()
    {
        if (!PathTranslator.TryToWindows(Target, CallerInfo.Windows, out var normalized, out _) ||
            !PathIdentity.Comparer.Equals(normalized, Target) ||
            !string.Equals(Path.GetExtension(Target), ".sldprt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("This edit requires one saved open part.");
        new ClosedPartEdit(Dimension, Metres).Validate();
    }
}
