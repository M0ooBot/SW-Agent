using SwAgent.Spikes;
using Xunit;

namespace SwAgent.Win32.Tests;

public sealed class DisposableSolidWorksTests : IDisposable
{
    private static readonly byte[] Bmp = [(byte)'B', (byte)'M', 0, 0];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0];

    // A folder of the test's own: the user's temporary folder is never read or swept here.
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"swt-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Make(string name, byte[] head)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, head);
        return path;
    }

    private string[] Names() => [.. Directory.GetFiles(_folder).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal)];

    [Fact]
    public void Only_the_images_with_those_names_made_in_the_run_are_deleted()
    {
        File.SetCreationTimeUtc(Make("swt1.tmp", Bmp), DateTime.UtcNow.AddHours(-1));
        File.SetCreationTimeUtc(Make("swt2.tmp", Bmp), DateTime.UtcNow.AddHours(1));
        var from = DateTime.UtcNow.AddSeconds(-1);
        Make("swt0.tmp", Bmp);
        Make("SWTABCD.TMP", Png);
        foreach (var name in new[] { "swt.tmp", "swt12345.tmp", "swtG.tmp", "swt-notes.tmp", "other.tmp", "swt3.tmpx" })
            Make(name, Bmp);
        Make("swt4.tmp", [0x89, 0x50, 0, 0, 0, 0, 0, 0]);
        Make("swt5.tmp", [1, 2, 3]);
        Make("swt6.tmp", [(byte)'B']);

        Assert.Equal((2, 3), DisposableSolidWorks.SweepTemp(_folder, from, DateTime.UtcNow.AddSeconds(1)));

        Assert.Equal(["other.tmp", "swt-notes.tmp", "swt.tmp", "swt1.tmp", "swt12345.tmp", "swt2.tmp", "swt3.tmpx", "swt4.tmp",
            "swt5.tmp", "swt6.tmp", "swtG.tmp"], Names());
    }

    [Fact]
    public void A_start_is_refused_when_the_names_are_running_out()
    {
        Make("swt1.tmp", Bmp);
        Make("swt2.tmp", Bmp);
        Make("swt-notes.tmp", Bmp);

        DisposableSolidWorks.RefuseWhenTempIsFull(_folder, 2);
        var refused = Assert.Throws<InvalidOperationException>(() => DisposableSolidWorks.RefuseWhenTempIsFull(_folder, 1));

        Assert.StartsWith("2 swt*.tmp files", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_executable_of_another_version_is_refused()
    {
        var executable = Environment.ProcessPath!;
        var major = System.Diagnostics.FileVersionInfo.GetVersionInfo(executable).FileMajorPart;

        DisposableSolidWorks.RefuseWrongVersion(executable, major);
        Assert.Throws<InvalidOperationException>(() => DisposableSolidWorks.RefuseWrongVersion(executable, major + 1));
    }

    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static bool Look(DisposableSolidWorks.IdleClock clock, double second, double processor, bool idle = true) =>
        clock.Look(TimeSpan.FromSeconds(processor), Start.AddSeconds(second), idle);

    [Fact]
    public void Idle_takes_the_whole_settling_time()
    {
        var clock = new DisposableSolidWorks.IdleClock();

        Assert.False(Look(clock, 0, 100));
        Assert.False(Look(clock, 59, 111));
        Assert.True(Look(clock, 60, 112));
        Assert.Equal((TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(60)), clock.Measured);
    }

    [Fact]
    public void Processor_time_counts_over_the_whole_of_it_and_not_from_look_to_look()
    {
        var clock = new DisposableSolidWorks.IdleClock();
        Look(clock, 0, 0);

        // A burst of a whole core for two seconds is nothing over a minute; a look right after another says the same.
        Assert.False(Look(clock, 2, 2));
        Assert.True(Look(clock, 60, 3));
        Assert.True(Look(clock, 60.001, 3.001));
    }

    [Fact]
    public void Too_much_processor_time_or_a_look_that_finds_it_busy_starts_the_time_again()
    {
        var clock = new DisposableSolidWorks.IdleClock();
        Look(clock, 0, 0);
        Assert.False(Look(clock, 30, 13));
        Assert.False(Look(clock, 60, 13));
        Assert.True(Look(clock, 90, 13));

        Assert.False(Look(clock, 91, 13, idle: false));
        Assert.False(Look(clock, 92, 13));
        Assert.False(Look(clock, 151, 13));
        Assert.True(Look(clock, 152, 13));
    }
}
