namespace SwAgent.Core.Ipc;

/// <summary>The one driving dimension that a closed standalone part write may change.</summary>
public sealed record ClosedPartEdit(string Dimension, double Metres)
{
    /// <summary>The supported compiled body for the confirmed native-part write lane.</summary>
    public const string Code = """Kit.Docs.EditClosedPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } Kit.Docs.Save(part); });""";

    internal void Validate()
    {
        if (Dimension is not { Length: > 2 and <= 255 } || Dimension.Count(c => c == '@') != 1 ||
            Dimension.StartsWith('@') || Dimension.EndsWith('@') || Dimension.Any(char.IsControl) ||
            !string.Equals(Dimension.Trim(), Dimension, StringComparison.Ordinal) ||
            !double.IsFinite(Metres) || Metres <= 0)
            throw new ArgumentException("A closed part edit requires a fully qualified driving-dimension name and a positive finite value in metres.");
    }
}
