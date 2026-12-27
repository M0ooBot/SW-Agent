using System.Reflection;
using System.Runtime.Loader;
using SolidWorks.Interop.sldworks;

namespace SwAgent.Spikes.Spike14;

/// <summary>SW-Agent's own part content read, taken from a built SwAgent.Host.dll, so one probe runs against any build.</summary>
internal sealed class ContentReader
{
    private readonly MethodInfo _read;
    private readonly object _exact;

    public ContentReader(string host)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(host))!;
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            Path.Combine(folder, name.Name + ".dll") is var file && File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(host));
        var documents = assembly.GetType("SwAgent.Host.Jobs.AgentDocuments", true)!;
        _read = documents.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "ReadAssemblyPartContent" && method.GetParameters().Length == 6);
        _exact = Enum.Parse(_read.GetParameters()[3].ParameterType, "Exact");
    }

    public string Read(ModelDoc2 model, string name)
    {
        var configuration = model.ConfigurationManager.ActiveConfiguration.Name;
        try { return (string)_read.Invoke(null, [model, configuration, name, _exact, CancellationToken.None, false])!; }
        catch (TargetInvocationException error) { return "REFUSED " + error.InnerException!.Message; }
    }
}
