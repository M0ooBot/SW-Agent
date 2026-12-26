#if DEBUG
using SwAgent.Core;
using SwAgent.Host.Jobs;
using SwAgent.Host.Verification;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

/// <summary>SPEC/12: the cheaper readers are off unless a test instance names them, and the comparison lists every difference.</summary>
public sealed class CheaperReadsSettingTests
{
    [Fact]
    public void Only_the_readers_that_passed_are_on_unless_a_test_instance_names_others()
    {
        foreach (var read in Enum.GetValues<CheaperRead>().Where(read => read != CheaperRead.None))
            Assert.Equal((CheaperReads.Passed & read) != 0, CheaperReads.Uses(read));

        var unknown = new List<string>();
        Assert.Equal(CheaperRead.MateTable | CheaperRead.SketchArrays | CheaperRead.FeatureList | CheaperRead.OneWalk,
            CheaperReads.Parse("mate-table, sketch-arrays\r\nfeature-list ONE-WALK all", unknown.Add));
        Assert.Equal(CheaperRead.None, CheaperReads.Parse("none", unknown.Add));
        Assert.Equal(["all"], unknown);

        // A normal install reads the file of no one.
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, CheaperReads.FileName), "none");
            CheaperReads.Load(new DataRoot(root), (_, _) => { });
            Assert.True(CheaperReads.Uses(CheaperReads.Passed));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Every_difference_is_counted_and_placed()
    {
        var (count, paths) = CheapReadsJob.Differences("""{"a":[1,2],"b":{"c":true}}""", """{"a":[1,3,4],"b":{"c":false}}""");

        Assert.Equal(3, count);
        Assert.Equal(["$.a[1]: 2 -> 3", "$.a[2]: nothing -> 4", "$.b.c: true -> false"], paths.Select(path => (string)path!));
    }
}
#endif
