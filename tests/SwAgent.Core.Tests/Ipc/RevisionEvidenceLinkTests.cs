using System.Net;
using System.Text.RegularExpressions;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

public sealed partial class RevisionEvidenceLinkTests
{
    [Fact]
    public void Qualification_evidence_links_resolve_in_the_source_tree()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "SPEC")))
            root = root.Parent;
        Assert.NotNull(root);

        const string repository = "https://github.com/M0ooBot/SW-Agent/blob/main/";
        var links = StepRevisionQualification.Rows.Values.SelectMany(policy =>
            policy.Verified.Select(item => item.Evidence).Concat(policy.KnownLimits.Select(item => item.Evidence)));
        foreach (var link in links.Distinct(StringComparer.Ordinal))
        {
            Assert.StartsWith(repository, link, StringComparison.Ordinal);
            var uri = new Uri(link);
            var prefix = new Uri(repository).AbsolutePath;
            Assert.StartsWith(prefix, uri.AbsolutePath, StringComparison.Ordinal);
            var relative = Uri.UnescapeDataString(uri.AbsolutePath[prefix.Length..]);
            var path = root.FullName;
            foreach (var segment in relative.Split('/'))
            {
                // GitHub paths are case-sensitive even when the test runs on Windows.
                var entry = Directory.EnumerateFileSystemEntries(path)
                    .SingleOrDefault(candidate => Path.GetFileName(candidate).Equals(segment, StringComparison.Ordinal));
                Assert.True(entry is not null, $"Evidence path {relative} is missing or has different casing: {link}");
                path = entry!;
            }
            Assert.True(File.Exists(path), $"Evidence link must point to a file: {link}");

            if (uri.Fragment.Length > 0)
                Assert.True(HeadingSlugs(File.ReadLines(path)).Contains(Uri.UnescapeDataString(uri.Fragment[1..])),
                    $"Evidence anchor does not match a GitHub heading slug: {link}");
        }
    }

    [Fact]
    public void Heading_slugs_match_GitHub_for_punctuation_formatting_and_duplicates()
    {
        string[] markdown =
        [
            "# Installed X3.1 assembly creation and cleanup",
            "# Stock Release on exact SP1.1",
            "## Link to [**Édition**](./details.md) and CODE_TOKEN ##",
            "### Link to Édition and CODE_TOKEN",
            "~~~markdown",
            "# A heading inside a code fence",
            "~~~",
        ];
        string[] expected =
        [
            "installed-x31-assembly-creation-and-cleanup",
            "link-to-édition-and-code_token",
            "link-to-édition-and-code_token-1",
            "stock-release-on-exact-sp11",
        ];
        Assert.Equal(expected, HeadingSlugs(markdown).Order(StringComparer.Ordinal));
    }

    private static HashSet<string> HeadingSlugs(IEnumerable<string> lines)
    {
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        string? openingFence = null;
        foreach (var line in lines)
        {
            var fence = CodeFence().Match(line);
            if (openingFence is not null)
            {
                if (fence.Success && fence.Groups[1].Value.StartsWith(openingFence, StringComparison.Ordinal)
                    && fence.Groups[2].Value.Trim().Length == 0)
                    openingFence = null;
                continue;
            }
            if (fence.Success)
            {
                openingFence = fence.Groups[1].Value;
                continue;
            }

            var heading = AtxHeading().Match(line);
            if (!heading.Success)
                continue;

            // Use the rendered heading text. GitHub lowercases it, removes punctuation
            // (including dots), preserves dashes and underscores, and replaces spaces.
            var title = ClosingHashes().Replace(heading.Groups[1].Value.Trim(), "");
            title = HtmlTag().Replace(InlineLink().Replace(title, "$1"), "");
            var slug = SlugPunctuation().Replace(WebUtility.HtmlDecode(title).ToLowerInvariant(), "").Replace(' ', '-');
            var unique = slug;
            for (var suffix = 1; !slugs.Add(unique); suffix++)
                unique = $"{slug}-{suffix}";
        }
        return slugs;
    }

    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeFence();

    [GeneratedRegex(@"^ {0,3}#{1,6}[ \t]+(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex AtxHeading();

    [GeneratedRegex(@"[ \t]+#+$", RegexOptions.CultureInvariant)]
    private static partial Regex ClosingHashes();

    [GeneratedRegex(@"!?\[([^\]]+)\]\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex InlineLink();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}\p{Pc} _-]", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPunctuation();
}
