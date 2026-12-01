using System.Text.Encodings.Web;
using System.Text.Json;

namespace SwAgent.Core;

/// <summary>
/// How tool results are written as JSON text, wherever they are measured or saved (DESIGN.md §10.1):
/// the worker's cap and its full-result files, and the bridge's answers and cut. One setting, so the
/// 20,000-character cap means the same everywhere.
/// </summary>
public static class ResultJson
{
    /// <summary>
    /// The result cap in characters of this JSON (DESIGN.md §10.1): the worker cuts a long list to it, and the bridge cuts a
    /// result to it where a client receives it.
    /// </summary>
    public const int CapCharacters = 20_000;

    /// <summary>
    /// Non-ASCII text and <c>&lt;</c>, <c>&gt;</c>, <c>&amp;</c>, <c>'</c> are written as they are (results go to
    /// MCP clients and files, never into HTML): a name in Japanese stays readable and costs its own
    /// length against the cap, not six characters a letter.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
