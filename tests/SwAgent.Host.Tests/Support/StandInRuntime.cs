using SolidWorks.Interop.sldworks;
using Xunit;

namespace SwAgent.Host.Tests.Support;

/// <summary>A Kit runtime over a stand-in SolidWorks.</summary>
internal sealed class StandInRuntime(ISldWorks app) : IKitRuntime
{
    public ISldWorks App { get; } = app;

    public CancellationToken Cancel => TestContext.Current.CancellationToken;

    public CallerContext Caller => CallerContext.Windows;

    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
        throw new InvalidOperationException("The stand-in has every document open.");
}
