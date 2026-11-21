using System.Text.Json;
using System.Text.Json.Serialization;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>A guarded edit of one driving length on one visible saved part.</summary>
public sealed record LivePartDimensionEdit(string Target, string Dimension, double Metres,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SaveToCurrentPath = false)
{
    /// <summary>The reviewed snippet body that receives the live part edit grant.</summary>
    public const string Code = """Kit.Docs.EditOpenPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } });""";

    /// <summary>The reviewed snippet body for explicitly saving the bound live part.</summary>
    public const string SaveCode = """Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);""";

    /// <summary>Recognizes only the exact reviewed body and binds its declared scope.</summary>
    public static LivePartDimensionEdit? Bind(JsonElement payload, DocumentWriteInspection inspection)
    {
        var fields = SnippetRequest.Fields(payload);
        var code = fields.GetValueOrDefault("code").GetString()?.Trim();
        var saves = inspection.Effect == "modifies-models" && code == SaveCode;
        if (!saves && (inspection.Effect != "edits-open-document" || code != Code))
            return null;
        if (saves && (inspection.Targets is not [var proposed] ||
            !string.Equals(Path.GetExtension(proposed), ".sldprt", StringComparison.OrdinalIgnoreCase)))
            return null; // Preserve the ownership and dirty-component diagnostics for other declared scopes.
        if (inspection.NewDocument is not null || inspection.Targets is not [var target])
            throw new ArgumentException("This edit requires one saved open part.");
        var parameters = fields.GetValueOrDefault("params");
        if (parameters.ValueKind != JsonValueKind.Object ||
            parameters.EnumerateObject().Any(item => item.Name is not ("dimension" or "metres")) ||
            !parameters.TryGetProperty("dimension", out var name) || name.ValueKind != JsonValueKind.String ||
            !parameters.TryGetProperty("metres", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out var metres))
            throw new ArgumentException("Specify params.dimension and params.metres for a live driving length edit.");
        var edit = new LivePartDimensionEdit(target, name.GetString()!, metres, saves);
        edit.Validate();
        return edit;
    }

    /// <summary>Validates the bound parameters on both sides of the worker boundary.</summary>
    public void Validate() => Validate(versionUpgrade: false);

    internal void Validate(bool versionUpgrade)
    {
        if (!PathTranslator.TryToWindows(Target, CallerInfo.Windows, out var normalized, out _) ||
            !PathIdentity.Comparer.Equals(normalized, Target) ||
            !string.Equals(Path.GetExtension(Target), ".sldprt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("This edit requires one saved open part.");
        if (versionUpgrade)
        {
            if (!SaveToCurrentPath || Dimension != string.Empty || Metres != 0)
                throw new ArgumentException("A version upgrade cannot authorize a dimension change.");
        }
        else
            new ClosedPartEdit(Dimension, Metres).Validate();
    }
}
