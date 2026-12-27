using System.Reflection;
using System.Runtime.Loader;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike14;

/// <summary>SW-Agent's own part content read, taken from a built SwAgent.Host.dll, so one probe compares builds in one
/// SolidWorks. Each build loads in a context of its own; the interop assemblies are the probe's.</summary>
internal sealed class ContentReader
{
    private readonly MethodInfo _read;
    private readonly object _exact;

    public ContentReader(string label, string host)
    {
        Label = label;
        var folder = Path.GetDirectoryName(Path.GetFullPath(host))!;
        var context = new AssemblyLoadContext(label);
        context.Resolving += (from, name) =>
            !name.Name!.StartsWith("SolidWorks.", StringComparison.Ordinal) && Path.Combine(folder, name.Name + ".dll") is var file
                && File.Exists(file) ? from.LoadFromAssemblyPath(file) : null;
        var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(host));
        var documents = assembly.GetType("SwAgent.Host.Jobs.AgentDocuments", true)!;
        _read = documents.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "ReadAssemblyPartContent" && method.GetParameters().Length == 6);
        _exact = Enum.Parse(_read.GetParameters()[3].ParameterType, "Exact");
    }

    public string Label { get; }

    /// <summary>The structure walk alone, with or without sketch relations, to see where a read's time goes.</summary>
    public void Structure(ModelDoc2 model, bool relations)
    {
        var capture = _read.DeclaringType!.Assembly.GetType("SwAgent.Host.Jobs.LivePartStructure", true)!
            .GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic)!;
        _ = capture.Invoke(null, [model, CancellationToken.None, false, relations, null, _exact, null, false, false, null]);
    }

    public string Read(ModelDoc2 model, string name)
    {
        var configuration = model.ConfigurationManager.ActiveConfiguration.Name;
        try { return (string)_read.Invoke(null, [model, configuration, name, _exact, CancellationToken.None, false])!; }
        catch (TargetInvocationException error) { return "REFUSED " + error.InnerException!.Message; }
    }
}
