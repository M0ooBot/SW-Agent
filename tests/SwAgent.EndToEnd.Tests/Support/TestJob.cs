using System.Diagnostics;
using SwAgent.Core.Processes;

namespace SwAgent.EndToEnd.Tests.Support;

/// <summary>
/// A kill-on-close job owned by the test process: every bridge a test starts goes in it, so none
/// outlives the test run however the run ends (a crash or a cancelled run included). Never
/// disposed by the tests; the process ending closes it.
/// </summary>
internal static class TestJob
{
    private static readonly Lazy<KillOnCloseJob> Job = new(() => new KillOnCloseJob());

    /// <summary>Puts a started process in the job.</summary>
    /// <param name="process">The process.</param>
    public static void Assign(Process process) => Job.Value.Assign(process);
}
