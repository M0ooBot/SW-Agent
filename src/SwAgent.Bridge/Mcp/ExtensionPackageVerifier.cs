using System.IO;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Tools;
using SwAgent.Core.Extensions;
using SwAgent.Extensions.Packaging;

namespace SwAgent.Bridge.Mcp;

internal static class ExtensionPackageVerifier
{
    internal static (InstalledExtension Package, ToolInfo[] Tools) Verify(
        string path, string tree, ExtensionRelease? release, IReadOnlyCollection<InstalledExtension> installed,
        int currentApi = ExtensionJobs.CurrentExtensionApi)
    {
        var report = Inspect(path, tree, release, installed, currentApi);
        if (!report.Accepted)
            throw new InvalidDataException(string.Join(Environment.NewLine, report.Problems.Select(problem => problem.Message)));
        var manifest = report.Manifest!;
        return (new(manifest.Id, manifest.Version, release?.Source.AbsoluteUri, report.Sha256!, manifest,
            report.WorkerHashes!, true, DateTimeOffset.UtcNow,
            manifest.Worker.Entries.SelectMany(entry => entry.Effects).Distinct(StringComparer.Ordinal).ToArray(),
            report.InventoryDigest), [.. report.Tools]);
    }

    internal static PackageReport Inspect(string path, string tree, ExtensionRelease? release,
        IReadOnlyCollection<InstalledExtension> installed, int currentApi = ExtensionJobs.CurrentExtensionApi)
    {
        var binding = release is null ? null : new ReleaseBinding(release.Owner, release.FileName, release.Size, release.Digest);
        var options = new VerifyOptions(tree, binding, Installed(installed), currentApi);
        return ExtensionPackage.Verify(path, options, BridgeVersions.Current().Bridge, BuiltKit.Version);
    }

    internal static void ValidateInstalled(string folder, InstalledExtension package)
    {
        try { ExtensionPackage.ValidateInstalled(folder, package); }
        catch (PackageContentException error) { throw new InvalidDataException(error.Message, error); }
    }

    internal static ToolInfo[] ReadTools(string folder, ExtensionManifest manifest) => ExtensionPackage.ReadTools(folder, manifest);

    internal static bool ValidFrontendStartup(int seconds) => ExtensionPackage.ValidFrontendStartup(seconds);

    internal static void CheckPrefix(ExtensionManifest manifest, IEnumerable<InstalledExtension> installed) =>
        ExtensionPackage.CheckPrefix(manifest, Installed(installed));

    private static InstalledPackage[] Installed(IEnumerable<InstalledExtension> installed) =>
        [.. installed.Select(package => new InstalledPackage(package.Id, package.Manifest.ToolPrefix))];
}
