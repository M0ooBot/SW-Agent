using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text;

namespace SwAgent.Bridge.Plugin;

/// <summary>
/// The JSON of the generated plugin files (SPEC/03 §15), in the form tools/lib/install.ps1's
/// <c>ConvertTo-JsonText</c> wrote before the bridge took the generation over, so a file the bridge
/// writes equals the one the dev install wrote: two-space indentation, <c>": "</c> after a name, an
/// array of scalars on one line (<c>["a", "b"]</c>), other arrays and objects one member per line,
/// <c>{}</c> and <c>[]</c> when empty; in strings only <c>"</c>, <c>\</c> and control characters
/// escaped (<c>\n</c>, <c>\r</c>, <c>\t</c>, else <c>\u00xx</c>); LF line ends and a final newline.
/// </summary>
internal static class PluginJson
{
    private static readonly JsonDocumentOptions ReadOptions = new() { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow };

    /// <summary>Reads a JSON file that must hold an object.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The object.</returns>
    /// <exception cref="PluginGenerationException">The file is not a JSON object.</exception>
    public static JsonObject ReadObject(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8), documentOptions: ReadOptions) as JsonObject
                ?? throw new PluginGenerationException($"{path}: must hold a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new PluginGenerationException($"{path}: not valid JSON ({ex.Message}).", ex);
        }
    }

    /// <summary>Writes <paramref name="value"/> to <paramref name="path"/> as UTF-8 without a byte-order mark.</summary>
    /// <param name="path">The file (replaced).</param>
    /// <param name="value">The value.</param>
    public static void WriteFile(string path, JsonNode? value) => PluginText.WriteFile(path, Format(value));

    /// <summary>The text of <paramref name="value"/>, with a final newline.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The JSON text.</returns>
    public static string Format(JsonNode? value)
    {
        var text = new StringBuilder();
        Append(text, value, 0);
        return text.Append('\n').ToString();
    }

    private static void Append(StringBuilder text, JsonNode? value, int depth)
    {
        switch (value)
        {
            case null:
                text.Append("null");
                break;
            case JsonObject obj when obj.Count == 0:
                text.Append("{}");
                break;
            case JsonObject obj:
                text.Append("{\n");
                var first = true;
                foreach (var (name, member) in obj)
                {
                    if (!first)
                        text.Append(",\n");
                    first = false;
                    Indent(text, depth + 1);
                    AppendString(text, name);
                    text.Append(": ");
                    Append(text, member, depth + 1);
                }
                text.Append('\n');
                Indent(text, depth);
                text.Append('}');
                break;
            case JsonArray array when array.Count == 0:
                text.Append("[]");
                break;
            case JsonArray array when array.All(item => item is null or JsonValue):
                text.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                        text.Append(", ");
                    Append(text, array[i], depth + 1);
                }
                text.Append(']');
                break;
            case JsonArray array:
                text.Append("[\n");
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                        text.Append(",\n");
                    Indent(text, depth + 1);
                    Append(text, array[i], depth + 1);
                }
                text.Append('\n');
                Indent(text, depth);
                text.Append(']');
                break;
            case JsonValue scalar:
                AppendScalar(text, scalar);
                break;
            default:
                throw new ArgumentException($"Cannot write a {value.GetType().Name} as JSON.", nameof(value));
        }
    }

    private static void AppendScalar(StringBuilder text, JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                AppendString(text, value.GetValue<string>());
                break;
            case JsonValueKind.True:
                text.Append("true");
                break;
            case JsonValueKind.False:
                text.Append("false");
                break;
            case JsonValueKind.Null:
                text.Append("null");
                break;
            case JsonValueKind.Number:
                // The number as it was read (or as System.Text.Json writes a CLR number): invariant culture.
                text.Append(value.ToJsonString());
                break;
            default:
                throw new ArgumentException($"Cannot write a JSON {value.GetValueKind()} as a scalar.", nameof(value));
        }
    }

    private static void AppendString(StringBuilder text, string value)
    {
        text.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"':
                    text.Append("\\\"");
                    break;
                case '\\':
                    text.Append("\\\\");
                    break;
                case '\n':
                    text.Append("\\n");
                    break;
                case '\r':
                    text.Append("\\r");
                    break;
                case '\t':
                    text.Append("\\t");
                    break;
                case < ' ':
                    text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default:
                    text.Append(c);
                    break;
            }
        }
        text.Append('"');
    }

    private static void Indent(StringBuilder text, int depth) => text.Append(' ', depth * 2);
}
