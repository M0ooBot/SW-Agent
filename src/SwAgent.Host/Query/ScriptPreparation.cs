using System.Reflection;
using System.Runtime.CompilerServices;

namespace SwAgent.Host.Query;

/// <summary>
/// Compiles a loaded script's methods to machine code before the job reaches the STA thread, so that a rewritten image the runtime
/// rejects is found before anything has run, not at a method's first call in the middle of a write. Nothing of the script runs:
/// preparing a method does not call it or a type's static constructor.
/// </summary>
internal static class ScriptPreparation
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
        BindingFlags.Instance | BindingFlags.DeclaredOnly;

    /// <summary>Prepares every method that has no type parameters of its own; throws what the runtime throws for one it rejects.</summary>
    internal static void Prepare(Assembly assembly)
    {
        foreach (var type in assembly.GetTypes().Where(type => !type.ContainsGenericParameters))
        {
            foreach (var method in type.GetMethods(Declared).Cast<MethodBase>()
                .Concat(type.GetConstructors(Declared).Where(constructor => !constructor.IsStatic)))
            {
                if (!method.ContainsGenericParameters && method.GetMethodBody() is not null)
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);
            }
        }
    }
}
