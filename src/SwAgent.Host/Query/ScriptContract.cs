using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SwAgent.Host.Query;

internal enum CompileContract
{
    Query,
    Script,
}

/// <summary>The embedded contract and the exportable template come from the same file.</summary>
internal static class ScriptContract
{
    internal const string ClassName = "SwAgentScript";
    internal const string MappedPath = "script";
    private const string BodyMarker = "// SWAGENT_SCRIPT_BODY";

    internal static readonly Lazy<ScriptTemplate> Template = new(LoadTemplate);

    internal static readonly Lazy<Assembly[]> InteropAssemblies = new(() =>
        [typeof(ISldWorks).Assembly, typeof(swDocumentTypes_e).Assembly]);

    internal static readonly Lazy<string> ReferenceIdentity = new(() =>
        string.Join("\n", InteropAssemblies.Value.Select(assembly =>
            $"{assembly.FullName} {assembly.ManifestModule.ModuleVersionId}")));

    private static ScriptTemplate LoadTemplate()
    {
        using var stream = typeof(ScriptContract).Assembly.GetManifestResourceStream("SwAgent.ScriptWrapper.cs")
            ?? throw new InvalidOperationException("The script wrapper resource is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd().ReplaceLineEndings("\n");
        var marker = text.IndexOf(BodyMarker, StringComparison.Ordinal);
        if (marker < 0 || marker != text.LastIndexOf(BodyMarker, StringComparison.Ordinal))
            throw new InvalidOperationException("The script wrapper must have one body marker.");
        var after = text[(marker + BodyMarker.Length)..];
        return new ScriptTemplate(
            text[..marker],
            after,
            after.IndexOf('}'),
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
    }

    internal sealed record ScriptTemplate(string Prefix, string Suffix, int CloseBraceOffset, string Identity);
}
