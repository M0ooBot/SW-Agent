using System.Reflection;
using System.Runtime.Loader;

namespace SwAgent.Host.Query;

/// <summary>
/// The collectible load context one compiled query lives in (SPEC/01 §8.2). It loads nothing
/// itself: the query's references (the framework and SwAgent.Kit) resolve to the worker's own
/// copies in the default context, so <c>Kit</c> sees the job's runtime.
/// </summary>
/// <param name="name">A name for diagnostics.</param>
internal sealed class QueryLoadContext(string name) : AssemblyLoadContext(name, isCollectible: true)
{
    /// <inheritdoc/>
    protected override Assembly? Load(AssemblyName assemblyName) => null;
}
