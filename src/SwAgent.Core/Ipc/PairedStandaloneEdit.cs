using System.Text.Json;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>One ordered batch per independently owned saved part.</summary>
public sealed record PairedStandaloneEdit(LivePartDimensionEdit First, LivePartDimensionEdit Second)
{
    /// <summary>The reviewed two-part Kit body.</summary>
    public const string Code = """
        Kit.Docs.EditOpenPart(ctx.Params.GetFiles("targets")[0], part =>
        {
            using (Kit.Batch(part))
                Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("firstMetres"));
        });
        Kit.Docs.EditOpenPart(ctx.Params.GetFiles("targets")[1], part =>
        {
            using (Kit.Batch(part))
                Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("secondMetres"));
        });
        """;

    private static readonly string NormalizedCode = Code.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>Recognizes the exact body and binds its two declared paths and values.</summary>
    public static PairedStandaloneEdit? Bind(JsonElement payload, DocumentWriteInspection inspection)
    {
        var fields = SnippetRequest.Fields(payload);
        if (inspection.Effect != "edits-open-document" ||
            fields.GetValueOrDefault("code").GetString()?.Trim().Replace("\r\n", "\n", StringComparison.Ordinal) != NormalizedCode)
            return null;
        if (inspection.NewDocument is not null || inspection.Targets is not [var first, var second])
            throw new ArgumentException("The reviewed paired edit requires two independently saved open parts.");
        var parameters = SnippetRequest.Fields(fields.GetValueOrDefault("params"), SnippetRequest.Tool);
        if (parameters.Count != 3 ||
            parameters.GetValueOrDefault("dimension") is not { ValueKind: JsonValueKind.String } dimension ||
            parameters.GetValueOrDefault("firstMetres") is not { ValueKind: JsonValueKind.Number } firstValue ||
            parameters.GetValueOrDefault("secondMetres") is not { ValueKind: JsonValueKind.Number } secondValue ||
            !firstValue.TryGetDouble(out var firstMetres) || !secondValue.TryGetDouble(out var secondMetres))
            throw new ArgumentException("Specify params.dimension, params.firstMetres and params.secondMetres for the paired edit.");
        var bound = new PairedStandaloneEdit(new(first, dimension.GetString()!, firstMetres), new(second, dimension.GetString()!, secondMetres));
        bound.Validate();
        return bound;
    }

    /// <summary>Validates both independent in-memory edit intents.</summary>
    public void Validate()
    {
        if (First is null || Second is null || First.SaveToCurrentPath || Second.SaveToCurrentPath ||
            First.Dimension != LivePartLoadedParent.Dimension || Second.Dimension != First.Dimension ||
            PathIdentity.Comparer.Equals(Path.GetFileName(First.Target), Path.GetFileName(Second.Target)))
            throw new ArgumentException("The reviewed paired edit requires distinct part names and the qualified driving dimension.");
        First.Validate();
        Second.Validate();
    }
}
