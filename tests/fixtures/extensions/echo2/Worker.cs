using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using SwAgent.Extensions;

[assembly: SupportedOSPlatform("windows")]

namespace Echo2;

public sealed class Revision : IExtensionJob
{
    public void Run(ExtensionJobContext ctx)
    {
        if (ctx.Job.TryGetProperty("delayMilliseconds", out var pause))
            Thread.Sleep(pause.GetInt32());
        ctx.SetResult(new { revision = ctx.Sw.RevisionNumber(), dependency = ReadDependency() });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ReadDependency() => Echo.Dependency.Version;
}
