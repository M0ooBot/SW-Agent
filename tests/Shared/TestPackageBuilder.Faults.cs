using System.Text.Json.Nodes;

namespace SwAgent.Tests.Shared;

/// <summary>A deliberate fault in a test package (SPEC/03 §13.6); the release-level ones (a wrong digest, a short download, an asset not uploaded) are the fake feed's.</summary>
internal enum PackageFault
{
    /// <summary>A good package.</summary>
    None,

    /// <summary>A zip entry <c>package.json</c> does not list.</summary>
    UnlistedFile,

    /// <summary>A file <c>package.json</c> lists is not in the zip.</summary>
    MissingFile,

    /// <summary>A file whose bytes are not those <c>package.json</c> hashed (same size).</summary>
    BadHash,

    /// <summary>A zip entry whose name breaks the path rule (a space).</summary>
    PathRuleName,

    /// <summary>Two zip entries whose names differ only in case.</summary>
    DuplicateNameInTwoCases,

    /// <summary>Two files with differently cased spellings of their shared directory.</summary>
    ConflictingDirectoryCase,

    /// <summary>A file and a directory with the same path.</summary>
    FileAndDirectoryClash,

    /// <summary>The zip path casing differs from the exact spelling listed in package.json.</summary>
    ListedPathCaseMismatch,

    /// <summary>A backup of the contribution skill is present in place of its actual SKILL.md.</summary>
    BackupSkillOnly,

    /// <summary>A zip entry marked as a symbolic link (Unix <c>S_IFLNK</c>).</summary>
    SymlinkEntry,

    /// <summary>A zip entry that extracts to more than the limit (<see cref="TestPackageBuilder.OversizedBytes"/> zeros).</summary>
    OversizedEntry,

    /// <summary><c>minKit</c> 99.0.0.</summary>
    TooNewMinKit,

    /// <summary>A script whose <c>package.json</c> metadata (irreversible) disagrees with its <c>script.json</c>.</summary>
    ScriptMetadataDisagrees,

    /// <summary>No <c>skills/sw-macro-contribute/</c> at all (listed nowhere).</summary>
    NoContributeSkill,

    /// <summary>No <c>skills/sw-macro-database/</c> at all (listed nowhere).</summary>
    NoDatabaseSkill,
}

/// <summary>The faults of <see cref="PackageFault"/>, through the happy path's hooks.</summary>
internal sealed partial class TestPackageBuilder
{
    /// <summary>The fault to build in.</summary>
    public PackageFault Fault { get; set; }

    /// <summary>The size of <see cref="PackageFault.OversizedEntry"/>'s entry: by default one byte over SPEC/03's 256 MiB.</summary>
    public int OversizedBytes { get; set; } = (256 << 20) + 1;

    /// <summary>The zip's bytes.</summary>
    /// <returns>The release asset.</returns>
    public byte[] ZipBytes()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "swagent-zip-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            WriteZip(path);
            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    partial void AdjustFiles(SortedDictionary<string, byte[]> files)
    {
        const string contributionSkill = "skills/sw-macro-contribute/SKILL.md";
        if (Fault == PackageFault.BackupSkillOnly)
            files.Add(contributionSkill + ".bak", files.Remove(contributionSkill, out var bytes) ? bytes : throw new InvalidOperationException("missing test skill"));
        var folder = Fault switch
        {
            PackageFault.NoContributeSkill => "skills/sw-macro-contribute/",
            PackageFault.NoDatabaseSkill => SkillFolder + "/",
            _ => null,
        };
        if (folder is null)
            return;
        foreach (var path in files.Keys.Where(p => p.StartsWith(folder, StringComparison.Ordinal)).ToList())
            files.Remove(path);
    }

    partial void AdjustPackageJson(JsonObject packageJson, SortedDictionary<string, byte[]> files)
    {
        switch (Fault)
        {
            case PackageFault.TooNewMinKit:
                packageJson["minKit"] = "99.0.0";
                break;
            case PackageFault.ScriptMetadataDisagrees:
                var script = packageJson["scripts"]!.AsArray()[0]!;
                script["irreversible"] = !script["irreversible"]!.GetValue<bool>();
                break;
        }
    }

    partial void AdjustZipEntries(List<TestZipEntry> entries)
    {
        const string skill = SkillFolder + "/SKILL.md";
        switch (Fault)
        {
            case PackageFault.UnlistedFile:
                entries.Add(new TestZipEntry(SkillFolder + "/unlisted.md", "# Not in package.json\n"u8.ToArray()));
                break;
            case PackageFault.MissingFile:
                entries.RemoveAll(e => e.Name == "skills/sw-macro-contribute/SKILL.md");
                break;
            case PackageFault.BadHash:
                var index = entries.FindIndex(e => e.Name == skill);
                var bytes = entries[index].Bytes.ToArray();
                bytes[^2] = bytes[^2] == (byte)'x' ? (byte)'y' : (byte)'x';
                entries[index] = entries[index] with { Bytes = bytes };
                break;
            case PackageFault.PathRuleName:
                entries.Add(new TestZipEntry(SkillFolder + "/entries/bad name.md", "# A space\n"u8.ToArray()));
                break;
            case PackageFault.DuplicateNameInTwoCases:
                entries.Add(new TestZipEntry("SKILLS/sw-macro-database/SKILL.md", entries.Single(e => e.Name == skill).Bytes));
                break;
            case PackageFault.ConflictingDirectoryCase:
                entries.Add(new TestZipEntry("SKILLS/extra.md", "extra"u8.ToArray()));
                break;
            case PackageFault.FileAndDirectoryClash:
                entries.Add(new TestZipEntry("skills", "file"u8.ToArray()));
                break;
            case PackageFault.ListedPathCaseMismatch:
                var caseIndex = entries.FindIndex(e => e.Name == skill);
                entries[caseIndex] = entries[caseIndex] with { Name = SkillFolder + "/skill.md" };
                break;
            case PackageFault.SymlinkEntry:
                entries.Add(new TestZipEntry(SkillFolder + "/link", "../../../Windows"u8.ToArray()) { ExternalAttributes = unchecked((int)0xA1FF0000) });
                break;
            case PackageFault.OversizedEntry:
                entries.Add(new TestZipEntry(SkillFolder + "/big.bin", new byte[OversizedBytes]));
                break;
        }
    }
}
