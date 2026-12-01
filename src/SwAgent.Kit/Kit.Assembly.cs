using SolidWorks.Interop.sldworks;

namespace SwAgent;

public static partial class Kit
{
    /// <summary>Guarded operations on the live assembly supplied through the current edit.</summary>
    public static class Assembly
    {
        /// <summary>Verifies that the current assembly is returned to its state at scope entry.</summary>
        public static IDisposable Restoring(ModelDoc2 document)
        {
            ArgumentNullException.ThrowIfNull(document);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IAssemblyScopeRuntime assembly)
                throw new InvalidOperationException("The current job does not grant a live assembly restoring scope.");
            return assembly.BeginRestoring(document);
        }

        /// <summary>Records the poses reached by a temporary move that did not trigger a rebuild.</summary>
        public static void ObserveMotion(ModelDoc2 document)
        {
            ArgumentNullException.ThrowIfNull(document);
            var runtime = KitRuntime.Required;
            runtime.Cancel.ThrowIfCancellationRequested();
            if (runtime is not IAssemblyScopeRuntime assembly)
                throw new InvalidOperationException("The current job does not grant assembly motion observations.");
            assembly.ObserveMotion(document);
        }
    }
}

internal interface IAssemblyScopeRuntime : IKitRuntime
{
    IDisposable BeginRestoring(ModelDoc2 document);
    void ObserveMotion(ModelDoc2 document);
}
