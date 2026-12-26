using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SwAgent.Bridge.Knowledge;
using SwAgent.Core.Errors;
using SwAgent.Core.Paths;

namespace SwAgent.Bridge.Tools;

/// <summary>
/// Renders the Kit reference from the installed XML documentation without loading Kit or its
/// interop dependencies into the bridge. Availability is per type. Entry status comes from the
/// active knowledge package on each call, including after a rollback.
/// </summary>
internal sealed partial class KitHelp(string xmlPath, IPathSystem? drives)
{
    /// <summary>The file name of Kit's XML documentation.</summary>
    public const string FileName = "SwAgent.Kit.xml";

    /// <summary>The types the reference covers, in the order the index lists them.</summary>
    private static readonly string[] Types =
    [
        "SwAgent.Kit.Read", "SwAgent.DocInfo", "SwAgent.DocHealthInfo", "SwAgent.RebuildIssueInfo", "SwAgent.RefInfo", "SwAgent.FeatureInfo", "SwAgent.PropInfo",
        "SwAgent.ConfigInfo", "SwAgent.MassPropertiesInfo", "SwAgent.BoundingBoxInfo", "SwAgent.PointMetres",
        "SwAgent.FaceQuery", "SwAgent.FaceSurfaceTypes", "SwAgent.FaceAxis", "SwAgent.Direction3",
        "SwAgent.FaceGeometryInfo", "SwAgent.BodyFaceInfo", "SwAgent.CylindricalFaceInfo", "SwAgent.PlanarFaceInfo",
        "SwAgent.FaceSurfaceCount", "SwAgent.ModelParts", "SwAgent.ModelInfo", "SwAgent.DimensionInfo", "SwAgent.BodyInfo",
        "SwAgent.ComponentInfo", "SwAgent.DocType", "SwAgent.Traverse", "SwAgent.SwPath",
        "SwAgent.Kit", "SwAgent.Kit.Docs", "SwAgent.Kit.Features", "SwAgent.Kit.Select", "SwAgent.Kit.Prefs",
        "SwAgent.ClosedPartEditor", "SwAgent.ScriptContext", "SwAgent.ScriptParams",
    ];

    private readonly Lazy<Reference?> _reference = new(() => Load(xmlPath), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The reference next to the running bridge.</summary>
    /// <param name="drives">Mapped-drive answers for rendering the file path for WSL callers.</param>
    /// <returns>The tool.</returns>
    public static KitHelp NextToBridge(IPathSystem? drives) => new(Path.Combine(AppContext.BaseDirectory, FileName), drives);

    /// <summary>Answers <c>kit_help</c>.</summary>
    /// <param name="name">A type or member name (<c>FeatureInfo</c>, <c>References</c>, <c>Kit.Read.FeatureTree</c>); null for the index.</param>
    /// <param name="caller">Who asks, for rendering <c>fullResultPath</c>.</param>
    /// <param name="package">A snapshot of the current installed knowledge package, if available.</param>
    /// <returns>The reference text, cut at a heading past the result cap.</returns>
    public ToolResult Answer(string? name, CallerInfo caller, KnowledgePackage? package = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (_reference.Value is not { } reference)
        {
            return ToolResult.Failure(ErrorCode.NotFound,
                $"The Kit reference is not installed: {xmlPath} is missing. tools/dev-install.ps1 copies SwAgent.Kit.xml next to the bridge. " +
                "Meanwhile the sw_query description lists the Kit.Read methods.");
        }

        string text;
        string summary;
        if (string.IsNullOrWhiteSpace(name))
        {
            text = reference.Index(package);
            summary = "The Kit reference lists availability for queries and full-API calls. kit_help(name) gives a type or member in full.";
        }
        else
        {
            var matches = reference.Find(name.Trim());
            if (matches.Count == 0)
                return ToolResult.Failure(ErrorCode.NotFound, $"Kit has no type or member named '{name.Trim()}' in the reference. kit_help() lists them.");
            text = string.Join("\n", matches.Select(m => m.Render(package)));
            summary = matches.Count == 1 ? $"Kit reference for {matches[0].DisplayName}." : $"{matches.Count} Kit reference entries match '{name.Trim()}'.";
        }

        var fullPath = PathTranslator.ToCaller(xmlPath, caller, drives);
        return ResultText.Fit(text, (shown, truncated) =>
        {
            List<(string, System.Text.Json.Nodes.JsonNode?)> fields = [("text", shown)];
            if (truncated)
            {
                fields.Add(("truncated", true));
                fields.Add(("fullResultPath", fullPath));
            }
            return ToolResult.Success(truncated ? summary + " Cut to the 20,000-character cap; the whole reference is Kit's XML documentation at fullResultPath." : summary, fields);
        }).Result;
    }

    private static Reference? Load(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var input = File.OpenRead(path);
            var document = XDocument.Load(input);
            var members = document.Root?.Element("members")?.Elements("member") ?? [];
            var entries = members
                .Select(m => (Id: (string?)m.Attribute("name") ?? "", Element: m))
                .Where(m => m.Id.Length > 2 && !m.Id.Contains("#ctor", StringComparison.Ordinal) && Covered(m.Id))
                .Select(m => new Entry(m.Id, m.Element))
                .ToList();
            return new Reference(entries);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool Covered(string id)
    {
        var name = id[2..];
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        if (paren >= 0)
            name = name[..paren];
        return id[0] == 'T' ? Types.Contains(name, StringComparer.Ordinal) : Types.Any(t => name.StartsWith(t + ".", StringComparison.Ordinal) && name.LastIndexOf('.') == t.Length);
    }

    private sealed class Reference(IReadOnlyList<Entry> entries)
    {
        public string Index(KnowledgePackage? package)
        {
            var text = new StringBuilder();
            text.Append("# Kit reference\n\nQueries call Kit.Read methods as Kit.Read.X(), Read.X() or X(). Paths may be Windows paths or, from WSL, POSIX paths.\n");
            foreach (var type in Types)
            {
                if (entries.FirstOrDefault(e => e.Kind == 'T' && e.FullName == type) is not { } typeEntry)
                    continue;
                text.Append("\n## ").Append(typeEntry.DisplayName).Append("\n\n");
                text.Append(typeEntry.Availability).Append("\n\n");
                if (typeEntry.Summary.Length > 0)
                    text.Append(typeEntry.Summary).Append("\n\n");
                foreach (var member in entries.Where(e => e.Kind != 'T' && e.TypeName == type))
                {
                    text.Append("- ").Append(member.Signature).Append(member.Summary.Length > 0 ? ": " + FirstSentence(member.Summary) : "").Append('\n');
                    if (member.Status(package) is { } status)
                        text.Append("  - ").Append(status).Append('\n');
                }
            }
            return text.ToString();
        }

        public List<Entry> Find(string name)
        {
            var wanted = name.Replace("SwAgent.", "", StringComparison.Ordinal);
            var paren = wanted.IndexOf('(', StringComparison.Ordinal);
            if (paren >= 0)
                wanted = wanted[..paren];
            return [.. entries.Where(e => e.Matches(wanted))];
        }
    }

    private sealed partial class Entry
    {
        public Entry(string id, XElement element)
        {
            Kind = id[0];
            var name = id[2..];
            var paren = name.IndexOf('(', StringComparison.Ordinal);
            var parameters = paren >= 0 ? name[(paren + 1)..^1] : null;
            FullName = paren >= 0 ? name[..paren] : name;
            TypeName = Kind == 'T' ? FullName : FullName[..FullName.LastIndexOf('.')];
            MemberName = FullName[(FullName.LastIndexOf('.') + 1)..];
            BatchDocument = FullName == "SwAgent.Kit.Batch" ? parameters : null;
            DisplayName = FullName.Replace("SwAgent.", "", StringComparison.Ordinal);
            Summary = Text(element.Element("summary"));
            Returns = Text(element.Element("returns"));
            var example = element.Element("example");
            Example = example is null ? null : string.Join(" ", example.Nodes().OfType<XText>()
                .Select(node => Collapse(node.Value)).Where(t => t.Length > 0));
            ExampleCode = example?.Element("code")?.Value.Trim();
            DatabaseId = (string?)element.Element("entry")?.Attribute("id");
            ScriptId = (string?)element.Element("packaged-script")?.Attribute("id");
            ScriptEntry = (string?)element.Element("packaged-script")?.Attribute("entry");
            Parameters = [.. element.Elements("param").Select(p => ((string?)p.Attribute("name") ?? "", Text(p)))];
            Signature = Kind switch
            {
                'M' => $"{MemberName}({string.Join(", ", ParameterList(parameters))})",
                'T' => DisplayName,
                _ => MemberName,
            };
        }

        public char Kind { get; }

        public string FullName { get; }

        public string TypeName { get; }

        public string MemberName { get; }

        public string DisplayName { get; }

        public string Signature { get; }

        public string Summary { get; }

        public string Returns { get; }

        private string? Example { get; }

        private string? ExampleCode { get; }

        private string? DatabaseId { get; }

        private string? ScriptId { get; }

        private string? ScriptEntry { get; }

        private string? BatchDocument { get; }

        public string Availability => BatchDocument switch
        {
            "SolidWorks.Interop.sldworks.ModelDoc2" => "Available on agent-v1 isolated creation and live edits for ctx.Document when sw_status advertises batch for the route.",
            "SwAgent.LivePartEditor" => "Available in full-API calls with an approved live-part edit grant.",
            _ => DefaultAvailability,
        };

        private string DefaultAvailability => FullName is "SwAgent.Kit.Batch" or "SwAgent.Kit.Docs.EditClosedPart" or "SwAgent.Kit.Docs.Save" or
            "SwAgent.Kit.Features.SetDrivingDimension" or "SwAgent.Kit.Features.Rename" or "SwAgent.Kit.Features.GroupInFolder" or
            "SwAgent.ClosedPartEditor"
            ? "Available in full-API calls with an approved closed-part edit grant."
            : ScriptId is { } scriptId
                ? $"Available only to the approved {scriptId} package script."
                : TypeName switch
            {
                "SwAgent.Kit.Prefs" => "Available in full-API calls with an approved preference grant. For agent-v1 in-memory edits, declare swInputDimValOnCreate in params.preferences when advertised by sw_status. Use it for every temporary change of a user option, never a raw SetUserPreference call: that option is the user's, and a throw or a crash leaves it changed.",
                "SwAgent.ScriptContext" or "SwAgent.ScriptParams" => "Available in sw_run_snippet and packaged scripts.",
                "SwAgent.Kit.Docs" or "SwAgent.Kit.Features" or "SwAgent.Kit.Select" => "Available in full-API calls.",
                _ => "Available in sw_query and full-API calls.",
            };

        public string? Status(KnowledgePackage? package)
        {
            if (DatabaseId is null)
                return null;

            var prefix = $"Database entry `{DatabaseId}`";
            if (package?.FindEntry(DatabaseId) is not { } entry)
                return prefix + " (status unknown).";

            var source = entry.Language.Count == 0 ? "entry" : string.Join(", ", entry.Language);
            if (ScriptId is { } id)
            {
                var umbrella = $"{prefix} (package {package.Version}): {source}: {FormatStatus(entry.Status, entry.Majors)}.";
                if (package.Scripts.FirstOrDefault(script => script.Id == id) is not { } script)
                    return $"{umbrella} Packaged script `{id}` is unavailable in this package.";
                var scriptStatus = $"Packaged script `{id}`: {FormatStatus(script.Status, script.Majors)}.";
                var scope = ScriptEntry is { } scriptEntry && package.FindEntry(scriptEntry) is not null
                    ? $" Scope and parameters: database entry `{scriptEntry}`."
                    : "";
                return $"{umbrella} {scriptStatus}{scope}";
            }
            var languages = entry.Recipe is { } recipe
                ? $"C# recipe: {FormatStatus(recipe.Status, recipe.Majors)}"
                : "C# recipe: status unknown";
            return $"{prefix} (package {package.Version}): {source}: {FormatStatus(entry.Status, entry.Majors)} · {languages}.";
        }

        private static string FormatStatus(string status, IReadOnlyList<int> majors) =>
            majors.Count == 0 ? status : $"{status} (SolidWorks revision majors {string.Join(", ", majors)})";

        public IReadOnlyList<(string Name, string Text)> Parameters { get; }

        public bool Matches(string wanted) =>
            string.Equals(DisplayName, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(MemberName, wanted, StringComparison.OrdinalIgnoreCase)
            || DisplayName.EndsWith("." + wanted, StringComparison.OrdinalIgnoreCase);

        public string Render(KnowledgePackage? package)
        {
            var text = new StringBuilder();
            var kind = Kind switch { 'T' => "type", 'M' => "method", 'P' => "property", 'F' => "value", _ => "member" };
            text.Append("## ").Append(Kind == 'T' ? DisplayName : TypeName.Replace("SwAgent.", "", StringComparison.Ordinal) + "." + Signature).Append(" (").Append(kind).Append(")\n\n");
            text.Append(Availability).Append("\n\n");
            if (Status(package) is { } status)
                text.Append(status).Append("\n\n");
            if (Summary.Length > 0)
                text.Append(Summary).Append("\n\n");
            foreach (var (name, about) in Parameters)
                text.Append("- ").Append(name).Append(": ").Append(about).Append('\n');
            if (Returns.Length > 0)
                text.Append("- returns: ").Append(Returns).Append('\n');
            if (Example is { Length: > 0 })
                text.Append('\n').Append(Example).Append('\n');
            if (ExampleCode is { Length: > 0 })
                text.Append("\n```csharp\n").Append(ExampleCode).Append("\n```\n");
            return text.ToString();
        }

        private IEnumerable<string> ParameterList(string? types)
        {
            if (string.IsNullOrEmpty(types))
                return [];
            var typeNames = SplitTypes(types).Select(ShortType).ToList();
            return typeNames.Select((t, i) => i < Parameters.Count ? $"{t} {Parameters[i].Name}" : t);
        }

        // Splits a doc-id parameter list on the commas outside braces (System.Func{A,B} is one type).
        private static IEnumerable<string> SplitTypes(string types)
        {
            var depth = 0;
            var start = 0;
            for (var i = 0; i < types.Length; i++)
            {
                if (types[i] == '{')
                    depth++;
                else if (types[i] == '}')
                    depth--;
                else if (types[i] == ',' && depth == 0)
                {
                    yield return types[start..i];
                    start = i + 1;
                }
            }
            yield return types[start..];
        }

        private static string ShortType(string type) => type switch
        {
            "System.String" => "string",
            "System.Boolean" => "bool",
            "System.Int32" => "int",
            "System.Double" => "double",
            "System.Object" => "object",
            _ => type.Replace("SolidWorks.Interop.sldworks.", "", StringComparison.Ordinal).Replace("SwAgent.", "", StringComparison.Ordinal).Replace("System.", "", StringComparison.Ordinal).Replace('{', '<').Replace('}', '>'),
        };

        private static string Text(XElement? element)
        {
            if (element is null)
                return "";
            var text = new StringBuilder();
            foreach (var node in element.Nodes())
            {
                switch (node)
                {
                    case XText t:
                        text.Append(t.Value);
                        break;
                    case XElement { Name.LocalName: "see" or "seealso" } see:
                        var target = (string?)see.Attribute("cref") ?? (string?)see.Attribute("langword") ?? "";
                        text.Append(target.Length > 2 && target[1] == ':' ? ShortName(target[2..]) : target);
                        break;
                    case XElement { Name.LocalName: "paramref" or "typeparamref" } reference:
                        text.Append((string?)reference.Attribute("name"));
                        break;
                    case XElement { Name.LocalName: "c" } code:
                        text.Append('`').Append(code.Value).Append('`');
                        break;
                    case XElement { Name.LocalName: "para" } para:
                        text.Append("\n\n").Append(Text(para)).Append("\n\n");
                        break;
                    case XElement other:
                        text.Append(Text(other));
                        break;
                }
            }
            return Collapse(text.ToString());
        }

        private static string ShortName(string name)
        {
            var paren = name.IndexOf('(', StringComparison.Ordinal);
            if (paren >= 0)
                name = name[..paren];
            return name.Replace("SwAgent.", "", StringComparison.Ordinal).Replace("System.", "", StringComparison.Ordinal);
        }

        // Runs of spaces and single line breaks become one space; paragraph breaks stay.
        private static string Collapse(string text) =>
            string.Join("\n\n", ParagraphBreak().Split(text).Select(p => Spaces().Replace(p, " ").Trim()).Where(p => p.Length > 0));

        [GeneratedRegex(@"\n\s*\n")]
        private static partial Regex ParagraphBreak();

        [GeneratedRegex(@"\s+")]
        private static partial Regex Spaces();
    }

    private static string FirstSentence(string text)
    {
        var line = text.Split("\n\n")[0];
        var stop = line.IndexOf(". ", StringComparison.Ordinal);
        return stop >= 0 ? line[..(stop + 1)] : line;
    }
}
