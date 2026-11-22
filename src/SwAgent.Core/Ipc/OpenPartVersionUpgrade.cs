using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>Exact packaged authority for one independently verified open part version upgrade.</summary>
public sealed record OpenPartVersionUpgrade(string PackageVersion, string ManifestSha256, string ScriptSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DryRun = false)
{
    /// <summary>The read-only lookup which routes the same public script for open and closed parts.</summary>
    public const string RouteTool = "inspect_version_upgrade_mode";

    /// <summary>The worker can verify and upgrade the exact open old-version part.</summary>
    public const string Capability = "open-part-version-upgrade-v1";

    /// <summary>The exact reviewed executable body of the open/closed recipe.</summary>
    public const string Code = """Kit.Docs.UpgradePartVersion(ctx.Params.GetFiles("targets").Single());""" + "\n";

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(PackageVersion) || !LivePartWriteScope.IsHash(ManifestSha256) ||
            !LivePartWriteScope.IsHash(ScriptSha256))
            throw new ArgumentException("The open part upgrade has no verified package identity.");
    }
}
