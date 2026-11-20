using SwAgent.Bridge.Knowledge;
using Xunit;

namespace SwAgent.Bridge.Tests.Knowledge;

/// <summary>How entry and gotcha bodies are cut for the index (SPEC/03 §8.3, the rule <c>lookup.py</c> follows too).</summary>
public sealed class MarkdownTests
{
    [Theory]
    [InlineData("---\nid: x\n---\n# Body\n", "# Body\n")]
    [InlineData("---\nid: x\n---\n\n# Body", "\n# Body")]
    [InlineData("---\r\nid: x\r\n---\r\n# Body\r\nline\rend", "# Body\nline\nend")]
    [InlineData("---\nid: x\n---", "")]
    [InlineData("---\r\nid: x\r\n---", "")]
    [InlineData("---\n---\nbody", "body")]
    [InlineData("---\n---", "")]
    [InlineData("---\nid: x\n---\nbody\n---\nmore", "body\n---\nmore")]
    [InlineData("---\nid: x\n--- \nbody", "---\nid: x\n--- \nbody")]
    [InlineData("---\nid: x\nno closing line\n", "---\nid: x\nno closing line\n")]
    [InlineData("# No front matter\n---\n", "# No front matter\n---\n")]
    [InlineData(" ---\nid: x\n---\nbody", " ---\nid: x\n---\nbody")]
    [InlineData("---", "---")]
    [InlineData("---\n", "---\n")]
    [InlineData("", "")]
    public void The_front_matter_is_cut_through_its_closing_line(string text, string body) =>
        Assert.Equal(body, Markdown.WithoutFrontMatter(text));
}
