#if HOLD_OFF_PROBE
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

/// <summary>Limits recipe smoke to the existing private fixture actors and their known Kit statements.</summary>
internal sealed record WriteRecipeProbe(string Code, ClosedPartEdit? Edit)
{
    internal static WriteRecipeProbe? Read(JsonElement args)
    {
        if (!args.TryGetProperty("recipeId", out var id) || id.ValueKind != JsonValueKind.String)
            return null;
        var recipe = id.GetString() switch
        {
            "curves-08-rebuild-once" or "features-04-read-a-features-dimensions" =>
                new WriteRecipeProbe(ClosedPartEdit.Code, new("D1@Boss-Extrude1", 0.025)),
            "curves-07-rename-a-feature" => new WriteRecipeProbe(ClosedPartEdit.RenameCode,
                new(Feature: new(ClosedPartFeatureEdit.Rename, "Boss-Extrude1", "E1 renamed extrusion"))),
            "curves-11-feature-tree-folders" => new WriteRecipeProbe(ClosedPartEdit.GroupCode,
                new(Feature: new(ClosedPartFeatureEdit.Group, "Boss-Extrude1", "E1 extrusion folder"))),
            "files-04-export-a-body-to-step" => new WriteRecipeProbe(ClosedStepPlan.PreferenceCode, null),
            _ => null,
        };
        if (recipe is null || args.EnumerateObject().Count() != 2 || !args.TryGetProperty("recipeSource", out var source) ||
            source.ValueKind != JsonValueKind.String || source.GetString() is not { Length: > 0 and <= 4096 } code)
            return null;
        var expected = SyntaxFactory.ParseSyntaxTree(recipe.Code).GetRoot();
        var actual = SyntaxFactory.ParseSyntaxTree(code).GetRoot();
        if (actual.ContainsDirectives || actual.ContainsDiagnostics ||
            !actual.DescendantTokens().Select(token => (token.RawKind, token.Text)).SequenceEqual(
                expected.DescendantTokens().Select(token => (token.RawKind, token.Text))))
            return null;
        return recipe with { Code = code };
    }
}
#endif
