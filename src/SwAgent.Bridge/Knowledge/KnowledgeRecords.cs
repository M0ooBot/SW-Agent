using System.Text.Json.Nodes;

namespace SwAgent.Bridge.Knowledge;

/// <summary>One entry of a schema-2 manifest (SPEC/03 §4.4), with its file's text.</summary>
/// <param name="Id">The entry id, such as <c>reading-01-walk-the-feature-tree</c>.</param>
/// <param name="Title">Its title.</param>
/// <param name="Path">Its path inside the skill folder, such as <c>entries/reading/01-….md</c>.</param>
/// <param name="Answers">The question it answers.</param>
/// <param name="Keywords">Its keywords.</param>
/// <param name="Api">The API members it uses.</param>
/// <param name="Language">The code languages the entry shows (descriptive; may be empty).</param>
/// <param name="Status">The entry status: <c>superseded</c> when <paramref name="SupersededBy"/> is set.</param>
/// <param name="VerifiedOn">Free text naming what was run, on what; or null.</param>
/// <param name="Majors">The effective revision majors (front matter plus passing evidence).</param>
/// <param name="Recipe">The C# recipe sidecar, or null.</param>
/// <param name="SupersededBy">The id of the entry that replaces this one, or null.</param>
/// <param name="Markdown">The entry file, as it is in the package.</param>
internal sealed record KnowledgeEntry(
    string Id,
    string Title,
    string Path,
    string Answers,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Api,
    IReadOnlyList<string> Language,
    string Status,
    string? VerifiedOn,
    IReadOnlyList<int> Majors,
    EntryRecipe? Recipe,
    string? SupersededBy,
    string Markdown);

/// <summary>An entry's C# recipe: its <c>.csx</c> sidecar (SPEC/03 §4.2, §4.4).</summary>
/// <param name="Path">The sidecar's path inside the skill folder, such as <c>entries/…/NN-slug.csx</c>.</param>
/// <param name="Status">The recipe's status.</param>
/// <param name="Majors">The recipe's effective majors.</param>
/// <param name="Effects">The header's <c>recipe-effects</c>.</param>
/// <param name="Params">The header's <c>recipe-param</c> lines, in order.</param>
/// <param name="Code">The whole sidecar file.</param>
internal sealed record EntryRecipe(
    string Path,
    string Status,
    IReadOnlyList<int> Majors,
    string Effects,
    IReadOnlyList<RecipeParam> Params,
    string Code);

/// <summary>One <c>// recipe-param:</c> header line (SPEC/03 §4.2).</summary>
/// <param name="Name">The parameter name (camelCase).</param>
/// <param name="Type">Its type: <c>string</c>, <c>bool</c>, <c>int</c>, <c>number</c>, <c>file</c>, <c>files</c> or <c>folder</c>.</param>
/// <param name="Required">Whether it is required.</param>
/// <param name="Description">The rest of the line.</param>
internal sealed record RecipeParam(string Name, string Type, bool Required, string Description);

/// <summary>One gotcha: its <c>gotchas.json</c> metadata (SPEC/03 §5) and its file's body.</summary>
/// <param name="Number">Its number (cited as G<i>n</i>).</param>
/// <param name="Id">Its id, such as <c>G22</c>.</param>
/// <param name="Title">Its title.</param>
/// <param name="Always">Whether it is on the always-list.</param>
/// <param name="Members">Its member tags: <c>Interface.Member</c> or <c>Member</c>.</param>
/// <param name="Languages">How the API is bound where it applies: <c>all</c>, <c>csharp</c>, <c>pywin32</c>, <c>late-bound</c>.</param>
/// <param name="Path">Its file inside the skill folder, such as <c>gotchas/022-….md</c>.</param>
/// <param name="Body">The file after its front matter (SPEC/03 §8.3), newlines normalised.</param>
internal sealed record Gotcha(
    int Number,
    string Id,
    string Title,
    bool Always,
    IReadOnlyList<ApiName> Members,
    IReadOnlyList<string> Languages,
    string Path,
    string Body);

/// <summary>One row of <c>api-ledger.json</c> (SPEC/03 §6).</summary>
/// <param name="Section">The section the row sits in (not always an interface name).</param>
/// <param name="Interface">The section's interface when its heading names exactly one, else null.</param>
/// <param name="Members">The members the row is about: <c>Interface.Member</c> or <c>Member</c>, as written.</param>
/// <param name="Form">The call form as written.</param>
/// <param name="Purpose">What the member is for.</param>
/// <param name="On">Where the member is (the section's On column), or null.</param>
/// <param name="Status">The row's status.</param>
/// <param name="Note">The original status wording when it says more than the status, or null.</param>
/// <param name="Provenance">Where the claim comes from, or null.</param>
/// <param name="Majors">The revision majors it was seen on.</param>
internal sealed record LedgerRow(
    string Section,
    string? Interface,
    IReadOnlyList<string> Members,
    string Form,
    string Purpose,
    string? On,
    string Status,
    string? Note,
    string? Provenance,
    IReadOnlyList<int> Majors)
{
    /// <summary><see cref="Members"/> parsed into interface and member parts.</summary>
    public IReadOnlyList<ApiName> Names { get; } = [.. Members.Select(ApiName.FromTag)];

    /// <summary>The interfaces the row names for its unqualified members: its <see cref="Interface"/> and those of its <see cref="On"/> cell (SPEC/03 §12.3).</summary>
    public IReadOnlyList<string> Interfaces { get; } = Interface is null ? ApiIdentifiers.InterfaceNames(On) : [Interface, .. ApiIdentifiers.InterfaceNames(On)];
}

/// <summary>One packaged script: its <c>script.json</c>, with the majors and hash <c>package.json</c> lists for it.</summary>
/// <param name="Id">The script id (its folder's name).</param>
/// <param name="Title">Its title.</param>
/// <param name="Params">Its <c>params</c> array as written, or null.</param>
/// <param name="Effects">Its declared effects, such as <c>writes-new-files</c>.</param>
/// <param name="Irreversible">Whether it is irreversible.</param>
/// <param name="Status">Its status.</param>
/// <param name="OpenTargets">Whether it opens its targets through <c>Kit.Docs</c>.</param>
/// <param name="Majors">The majors of its passing evidence (from <c>package.json</c>).</param>
/// <param name="Sha256">The SHA-256 of its <c>script.json</c> and <c>script.csx</c> bytes (from <c>package.json</c>).</param>
internal sealed record PackagedScript(
    string Id,
    string Title,
    JsonNode? Params,
    string Effects,
    bool Irreversible,
    string Status,
    bool OpenTargets,
    IReadOnlyList<int> Majors,
    string Sha256);

/// <summary>One file <c>package.json</c> lists (SPEC/03 §8.2).</summary>
/// <param name="Path">Its path in the package, with <c>/</c>.</param>
/// <param name="Sha256">Its SHA-256, 64 lower-case hex digits.</param>
/// <param name="Size">Its size in bytes.</param>
internal sealed record PackageFile(string Path, string Sha256, long Size);
