using System.Text;
using System.Text.Json.Nodes;
using SwAgent.Bridge.Knowledge;
using SwAgent.Bridge.Plugin;
using SwAgent.Tests.Shared;
using Xunit;

namespace SwAgent.Bridge.Tests.Plugin;

/// <summary>
/// The generator's pieces (SPEC/03 §15): the JSON form the dev install wrote, the skill template's one
/// pass, and the WSL template by <c>Expand-WslTemplate</c>'s rules.
/// </summary>
public sealed class PluginTemplatesTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Json_is_written_as_the_dev_install_wrote_it()
    {
        var value = JsonNode.Parse("""
            {"name": "sw-agent-local", "owner": {"name": "SW-Agent"}, "empty": {}, "none": [], "args": ["-c", "exec \"$HOME\""],
             "objects": [{"a": 1, "b": null}], "flags": [true, false, null, 30, 1.5], "text": "C:\\x\ty\u0001 <é> & ü"}
            """);

        Assert.Equal(
            "{\n" +
            "  \"name\": \"sw-agent-local\",\n" +
            "  \"owner\": {\n" +
            "    \"name\": \"SW-Agent\"\n" +
            "  },\n" +
            "  \"empty\": {},\n" +
            "  \"none\": [],\n" +
            "  \"args\": [\"-c\", \"exec \\\"$HOME\\\"\"],\n" +
            "  \"objects\": [\n" +
            "    {\n" +
            "      \"a\": 1,\n" +
            "      \"b\": null\n" +
            "    }\n" +
            "  ],\n" +
            "  \"flags\": [true, false, null, 30, 1.5],\n" +
            "  \"text\": \"C:\\\\x\\ty\\u0001 <é> & ü\"\n" +
            "}\n",
            PluginJson.Format(value));
    }

    [Fact]
    public void The_skill_template_is_filled_in_one_pass()
    {
        var builder = TestPackageBuilder.Standard("2.3.4");
        // Substituted text is never read again: a title holding a placeholder stays as it is.
        builder.Gotchas[0] = builder.Gotchas[0] with { Title = "Literal {{PACKAGE}} and {{ALWAYS}}" };
        var package = KnowledgePackage.Load(builder.WriteFolder(Path.Combine(_temp.Path, "pkg")));

        var skill = SkillTemplate.Fill("v{{PACKAGE}}\n{{ALWAYS}}\nend {{PACKAGE}}\n", package, "SKILL.md");

        Assert.Equal(
            "v2.3.4\n" +
            "- **G1** [Literal {{PACKAGE}} and {{ALWAYS}}](../sw-macro-database/" + package.Gotchas[0].Path + ")\n" +
            "- **G2** [The API is in metres, always](../sw-macro-database/gotchas/002-the-api-is-in-metres-always.md)\n" +
            "end 2.3.4\n",
            skill);
    }

    [Fact]
    public void A_package_with_no_always_gotcha_says_so_in_the_database_s_words()
    {
        var builder = TestPackageBuilder.Standard();
        for (var i = 0; i < builder.Gotchas.Count; i++)
            builder.Gotchas[i] = builder.Gotchas[i] with { Always = false };
        var package = KnowledgePackage.Load(builder.WriteFolder(Path.Combine(_temp.Path, "pkg")));

        Assert.Equal(SkillTemplate.EmptyAlways, SkillTemplate.RenderAlways(package));
        Assert.Equal(SkillTemplate.NoPackageAlways, SkillTemplate.RenderAlways(null));
    }

    [Theory]
    [InlineData("{{PACKAGE}} only", "lacks the placeholder {{ALWAYS}}")]
    [InlineData("{{ALWAYS}} only", "lacks the placeholder {{PACKAGE}}")]
    [InlineData("{{ALWAYS}} {{PACKAGE}} {{SCRIPTS}}", "neither")]
    [InlineData("{{ALWAYS}} {{PACKAGE}} {{always}}", "neither")]
    [InlineData("{{ALWAYS}} {{PACKAGE}} {{", "neither")]
    public void A_template_with_a_missing_or_unknown_placeholder_is_refused(string template, string expected)
    {
        var ex = Assert.Throws<PluginGenerationException>(() => SkillTemplate.Fill(template, null, "SKILL.md"));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_wsl_template_names_the_data_root_once_with_quotes_escaped()
    {
        var template = Write("t.sh", "a\r\nshim='@DATA_ROOT_WSL@/bin/SwAgent.Shim.exe'\nb\n");

        var text = WslTemplate.Expand(template, "/mnt/c/Users/O'Brien/x");

        Assert.Equal("a\r\nshim='/mnt/c/Users/O'\\''Brien/x/bin/SwAgent.Shim.exe'\nb\n", text);
        var output = Path.Combine(_temp.Path, "out.sh");
        PluginText.WriteFile(output, text);
        Assert.Equal(Encoding.UTF8.GetBytes("a\nshim='/mnt/c/Users/O'\\''Brien/x/bin/SwAgent.Shim.exe'\nb\n"), File.ReadAllBytes(output));
    }

    [Theory]
    [InlineData("no placeholder\n", "0 times")]
    [InlineData("@DATA_ROOT_WSL@ and @DATA_ROOT_WSL@\n", "2 times")]
    public void A_wsl_template_naming_the_placeholder_other_than_once_is_refused(string content, string expected)
    {
        var ex = Assert.Throws<PluginGenerationException>(() => WslTemplate.Expand(Write("t.sh", content), "/mnt/c"));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_wsl_template_with_a_byte_order_mark_is_refused()
    {
        var path = Path.Combine(_temp.Path, "bom.sh");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("x='@DATA_ROOT_WSL@'\n")]);

        var ex = Assert.Throws<PluginGenerationException>(() => WslTemplate.Expand(path, "/mnt/c"));

        Assert.Contains("byte order mark", ex.Message, StringComparison.Ordinal);
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_temp.Path, name);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(content));
        return path;
    }
}
