using System.Globalization;
using System.Text;

namespace SwAgent.Bridge.Knowledge;

/// <summary>
/// Builds an FTS5 MATCH expression from an agent's free text (SPEC/01 §9): the text is split into
/// tokens the way SQLite's <c>unicode61</c> tokenizer splits it (letters, digits and private-use
/// characters make tokens; everything else, <c>_</c> and <c>.</c> included, separates them); a token
/// that repeats an earlier one (ignoring case) is dropped; each token is wrapped in double quotes, with any quote inside doubled, and given a trailing <c>*</c>;
/// the tokens are joined with <c> OR </c>. Quoting keeps <c>AND</c>, <c>OR</c>, <c>NOT</c> and
/// <c>NEAR</c> plain words. Case and diacritics are left alone: FTS5 folds both when it tokenizes
/// the quoted strings.
/// </summary>
internal static class FtsQuery
{
    /// <summary>The MATCH expression, or null when the text has no tokens (then nothing is queried).</summary>
    /// <param name="text">Free text.</param>
    /// <returns>The expression, such as <c>"get"* OR "title"*</c>, or null.</returns>
    public static string? Build(string text)
    {
        var tokens = Tokenize(text).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return tokens.Count == 0 ? null : string.Join(" OR ", tokens.Select(Quote));
    }

    /// <summary>Splits text into <c>unicode61</c> tokens, in order.</summary>
    /// <param name="text">Free text.</param>
    /// <returns>The tokens; never empty strings.</returns>
    public static IReadOnlyList<string> Tokenize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (IsTokenCharacter(category) || (current.Length > 0 && IsMark(category)))
            {
                current.Append(rune.ToString());
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0)
            tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>One token as an FTS5 prefix phrase: <c>"token"*</c>, with quotes inside doubled.</summary>
    /// <param name="token">The token.</param>
    /// <returns>The phrase.</returns>
    internal static string Quote(string token) => "\"" + token.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"*";

    /// <summary>
    /// <c>unicode61</c>'s default token categories, <c>L* N* Co</c>. SQLite's tables date from an
    /// older Unicode version, so a few recent characters differ; text in the package and in agents'
    /// questions is not affected.
    /// </summary>
    private static bool IsTokenCharacter(UnicodeCategory category) => category is
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
        or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
        or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber
        or UnicodeCategory.PrivateUse;

    /// <summary>
    /// Combining marks stay with the token they follow: <c>unicode61</c> removes diacritics rather
    /// than splitting on them, and a mark on its own would make an empty phrase.
    /// </summary>
    private static bool IsMark(UnicodeCategory category) => category is
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
}
