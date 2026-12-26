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
    public void Nothing_is_on_without_a_test_instance_that_names_it()
    {
        foreach (var read in Enum.GetValues<CheaperRead>())
            Assert.False(CheaperReads.Uses(read));

        var unknown = new List<string>();
        Assert.Equal(CheaperRead.MateTable | CheaperRead.SketchArrays | CheaperRead.FeatureList | CheaperRead.OneWalk,
            CheaperReads.Parse("mate-table, sketch-arrays\r\nfeature-list ONE-WALK all", unknown.Add));
        Assert.Equal(["all"], unknown);

        // A normal install reads the file of no one.
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, CheaperReads.FileName), "mate-table sketch-arrays feature-list one-walk");
            CheaperReads.Load(new DataRoot(root), (_, _) => { });
            foreach (var read in Enum.GetValues<CheaperRead>())
                Assert.False(CheaperReads.Uses(read));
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
