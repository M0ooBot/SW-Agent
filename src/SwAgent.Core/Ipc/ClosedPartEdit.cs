using System.Globalization;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>The one action a closed standalone part write may take.</summary>
public sealed record ClosedPartEdit(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Dimension = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Metres = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ClosedPartFeatureEdit? Feature = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UpgradeVersion = false)
{
    /// <summary>The supported compiled body for the confirmed native-part write lane.</summary>
    public const string Code = """Kit.Docs.EditClosedPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } Kit.Docs.Save(part); });""";

    /// <summary>The reviewed body for setting the same driving length in multiple approved closed parts.</summary>
    public const string BatchCode = """foreach (var target in ctx.Params.GetFiles("targets")) { Kit.Docs.EditClosedPart(target, part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } Kit.Docs.Save(part); }); }""";

    /// <summary>The exact compiled body for a top-level feature rename.</summary>
    public const string RenameCode = """Kit.Docs.EditClosedPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) { Kit.Features.Rename(part, ctx.Params.GetString("feature"), ctx.Params.GetString("newName")); } Kit.Docs.Save(part); });""";

    /// <summary>The exact compiled body for putting one top-level feature into a new folder.</summary>
    public const string GroupCode = """Kit.Docs.EditClosedPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) { Kit.Features.GroupInFolder(part, ctx.Params.GetString("feature"), ctx.Params.GetString("folder")); } Kit.Docs.Save(part); });""";

    /// <summary>The exact reviewed package body for upgrading one closed part.</summary>
    public const string UpgradeCode = """Kit.Docs.UpgradeClosedPart(ctx.Params.GetFiles("targets").Single());""";

    /// <summary>The exact independently reviewed script body for these action parameters.</summary>
    [JsonIgnore]
    public string SupportedCode => UpgradeVersion ? UpgradeCode : Feature?.Operation switch
    {
        ClosedPartFeatureEdit.Rename => RenameCode,
        ClosedPartFeatureEdit.Group => GroupCode,
        _ => Code,
    };

    internal void Validate()
    {
        if (UpgradeVersion)
        {
            if (Dimension is not null || Metres is not null || Feature is not null)
                throw new ArgumentException("A version upgrade cannot include geometry or feature parameters.");
            return;
        }
        if (Feature is { } feature)
        {
            if (Dimension is not null || Metres is not null)
                throw new ArgumentException("A feature edit cannot include dimension parameters.");
            feature.Validate();
            return;
        }
        if (Dimension is not { Length: > 2 and <= 255 } || Dimension.Count(c => c == '@') != 1 ||
            Dimension.StartsWith('@') || Dimension.EndsWith('@') || Dimension.Any(IsUnsafeApprovalCharacter) ||
            !string.Equals(Dimension.Trim(), Dimension, StringComparison.Ordinal) ||
            Metres is not > 0 || !double.IsFinite(Metres.Value))
            throw new ArgumentException("A closed part edit requires a fully qualified driving-dimension name and a positive finite value in metres.");
    }

    internal static bool IsUnsafeApprovalCharacter(char character) => char.GetUnicodeCategory(character) is
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}

/// <summary>The approved top-level source feature and exact destination name.</summary>
public sealed record ClosedPartFeatureEdit(string Operation, string Name, string Destination)
{
    /// <summary>Rename a feature in place.</summary>
    public const string Rename = "rename";

    /// <summary>Put a feature inside a new feature folder.</summary>
    public const string Group = "group";

    internal void Validate()
    {
        if (Operation is not (Rename or Group) || !IsName(Name) || !IsName(Destination) ||
            string.Equals(Name, Destination, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A feature edit requires distinct ordinary source and destination names.");
    }

    private static bool IsName(string value) => value is { Length: > 0 and <= 255 } && value == value.Trim() &&
        !value.Contains('@') && !value.Contains("___EndTag___", StringComparison.OrdinalIgnoreCase) && !value.Any(ClosedPartEdit.IsUnsafeApprovalCharacter);
}
