using SwAgent.Host.Journal;

namespace SwAgent.Host.Jobs;

/// <summary>A read job's hold of <c>CommandInProgress</c> over one of Kit's own walks (SPEC/12 "CommandInProgress in reads").</summary>
internal sealed class KitWalkHold : IKitWalkHold
{
    private readonly IDisposable _section;

    private KitWalkHold(IDisposable section) => _section = section;

    /// <summary>Null outside a read job, so a write's walk is as it was.</summary>
    internal static IKitWalkHold? Take() => JobCommandScope.Walk() is { } section ? new KitWalkHold(section) : null;

    public void Between() => JobCommandScope.Between();

    public void Dispose() => _section.Dispose();
}
