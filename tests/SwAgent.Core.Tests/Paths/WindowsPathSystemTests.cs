using System.Diagnostics;
using SwAgent.Core.Extensions;
using SwAgent.Core.Paths;
using Xunit;

namespace SwAgent.Core.Tests.Paths;

/// <summary>
/// The real Windows resolver, on things a test can create without changing the machine:
/// a junction in a temporary folder (no elevation needed), case, 8.3 names. subst and mapped
/// drives would change the user's session, so they are covered with the fake resolver
/// (<see cref="PathCanonicalizerTests"/>).
/// </summary>
public sealed class WindowsPathSystemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SwAgent.Tests", Guid.NewGuid().ToString("N"));

    public WindowsPathSystemTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Worker_inventory_allows_a_junctioned_profile_but_refuses_a_junction_inside_worker()
    {
        var profile = Directory.CreateDirectory(Path.Combine(_root, "Profile")).FullName;
        var worker = Directory.CreateDirectory(Path.Combine(profile, "worker")).FullName;
        File.WriteAllText(Path.Combine(worker, "Extension.dll"), "bytes for inventory");
        var outer = Path.Combine(_root, "Link");
        CreateJunction(outer, profile);
        var linkedWorker = Path.Combine(outer, "worker");
        Assert.Equal("Extension.dll", Assert.Single(WorkerLibraryFiles.Capture(linkedWorker)).Key);

        var dependencies = Directory.CreateDirectory(Path.Combine(_root, "Dependencies")).FullName;
        var inner = Path.Combine(worker, "linked");
        CreateJunction(inner, dependencies);
        try
        {
            Assert.Contains("linked", Assert.Throws<IOException>(() => WorkerLibraryFiles.Capture(linkedWorker)).Message,
                StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(inner);
        }
    }

    [Fact]
    public void Existing_file_gets_its_on_disk_case()
    {
        var file = Path.Combine(_root, "Bracket.SLDPRT");
        File.WriteAllText(file, "not a model");
        var c = PathCanonicalizer.Windows;
        var canonical = c.Canonicalize(file.ToUpperInvariant());
        Assert.EndsWith(@"\Bracket.SLDPRT", canonical, StringComparison.Ordinal);
        Assert.True(c.AreSame(file, file.ToLowerInvariant()));
    }

    [Fact]
    public void Junction_resolves_to_its_target_for_existing_and_new_files()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "Real")).FullName;
        var link = Path.Combine(_root, "Link");
        CreateJunction(link, target);
        File.WriteAllText(Path.Combine(target, "a.sldprt"), "not a model");

        var c = PathCanonicalizer.Windows;
        Assert.True(c.AreSame(Path.Combine(link, "a.sldprt"), Path.Combine(target, "a.sldprt")));
        Assert.True(c.AreSame(Path.Combine(link, "sub", "new.sldprt"), Path.Combine(target, "sub", "new.sldprt")));
        Assert.False(c.AreSame(Path.Combine(link, "a.sldprt"), Path.Combine(_root, "a.sldprt")));
    }

    [Fact]
    public void Missing_path_resolves_through_its_existing_ancestor()
    {
        var c = PathCanonicalizer.Windows;
        var missing = Path.Combine(_root, "no", "such", "file.sldprt");
        Assert.True(c.AreSame(missing, missing.ToUpperInvariant()));
    }

    [Fact]
    public void System_drive_is_neither_subst_nor_mapped()
    {
        var fs = new WindowsPathSystem();
        var drive = Path.GetPathRoot(Environment.SystemDirectory)![0];
        Assert.Null(fs.GetSubstTarget(drive));
        Assert.Null(fs.GetNetworkDriveTarget(drive));
    }

    [Fact]
    public void Share_that_does_not_exist_is_an_error_not_missing()
    {
        var probe = new WindowsPathSystem().ProbeFinalPath(@"\\127.0.0.1\swagent-no-such-share-" + Guid.NewGuid().ToString("N") + @"\a.sldprt");
        Assert.Equal(FinalPathOutcome.Error, probe.Outcome);
        Assert.NotEqual(0, probe.ErrorCode);
    }

    [Fact]
    public void Missing_folder_on_an_existing_drive_is_missing() =>
        Assert.Equal(FinalPathProbe.Missing, new WindowsPathSystem().ProbeFinalPath(Path.Combine(_root, "no", "such", "file")));

    [Fact]
    public void Final_path_of_a_missing_path_is_missing() =>
        Assert.Equal(FinalPathProbe.Missing, new WindowsPathSystem().ProbeFinalPath(Path.Combine(_root, "missing")));

    [Fact]
    public void Names_win32_would_change_resolve_through_their_verbatim_form()
    {
        // A folder "Work " and a file "a." exist only through \\?\ paths.
        var folder = @"\\?\" + Path.Combine(_root, "Work ");
        Directory.CreateDirectory(folder);
        File.WriteAllText(folder + @"\a.", "not a model");

        var c = PathCanonicalizer.Windows;
        var file = PathTranslator.ToWindows(folder + @"\a.", CallerInfo.Windows);
        Assert.StartsWith(@"\\?\", file, StringComparison.Ordinal);
        var resolved = c.Resolve(file);
        Assert.True(resolved.Complete);
        Assert.EndsWith(@"\Work \a.", resolved.Path, StringComparison.Ordinal);
        Assert.True(c.AreSame(file, file.ToUpperInvariant()));
        Assert.False(c.AreSame(file, Path.Combine(_root, "Work", "a")));
    }

    public void Dispose()
    {
        try
        {
            // Deleting the junction first keeps Directory.Delete from following it.
            var link = Path.Combine(_root, "Link");
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(@"\\?\" + _root, recursive: true);
        }
        catch (IOException)
        {
            // Leftovers in %TEMP% are harmless.
        }
    }

    private static void CreateJunction(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "/c", "mklink", "/J", link, target })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, "mklink /J failed: " + process.StandardError.ReadToEnd());
    }
}
