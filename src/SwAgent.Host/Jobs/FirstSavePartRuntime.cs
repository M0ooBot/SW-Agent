using SolidWorks.Interop.sldworks;
using SwAgent.Core.Paths;

namespace SwAgent.Host.Jobs;

internal sealed class FirstSavePartRuntime(ISldWorks app, CallerContext caller, string title, string output, Action save,
    CancellationToken cancel) : IFirstSavePartRuntime
{
    private bool _attempted;
    internal bool Saved { get; private set; }
    public ISldWorks App => app;
    public CallerContext Caller => caller;
    public CancellationToken Cancel => cancel;

    public void FirstSaveOpenPart(string untitledTitle, SwPath destination)
    {
        cancel.ThrowIfCancellationRequested();
        if (_attempted || untitledTitle != title || !PathIdentity.Comparer.Equals(destination.WindowsPath, output))
            throw new IOException("The request does not identify the single approved visible untitled part and its exact destination.");
        _attempted = true;
        save();
        Saved = true;
    }

    public T WithHidden<T>(SwPath path, Func<ModelDoc2, T> read) =>
        throw new IOException("First save grants access only to its exact open part.");
}
