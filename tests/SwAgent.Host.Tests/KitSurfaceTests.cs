using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace SwAgent.Host.Tests;

/// <summary>
/// The rules SPEC/01 §3 sets for Kit's public surface: it uses no SwAgent.Core type (a query
/// compilation and the published v0 reference assembly need only Kit), and only SwAgent.Host sees
/// its internals (the per-job runtime setter).
/// </summary>
public sealed class KitSurfaceTests
{
    private static readonly Assembly KitAssembly = typeof(Kit).Assembly;

    [Fact]
    public void Public_surface_uses_no_core_type()
    {
        var offenders = new List<string>();
        foreach (var type in KitAssembly.GetExportedTypes())
        {
            Check(type.FullName!, type.BaseType);
            foreach (var i in type.GetInterfaces())
                Check(type.FullName!, i);

            const BindingFlags Visible = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var member in type.GetMembers(Visible))
            {
                var where = type.FullName + "." + member.Name;
                switch (member)
                {
                    case MethodBase method when method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly:
                        if (method is MethodInfo m)
                            Check(where, m.ReturnType);
                        foreach (var p in method.GetParameters())
                            Check(where, p.ParameterType);
                        break;
                    case PropertyInfo property when property.GetMethod is { } get && (get.IsPublic || get.IsFamily):
                        Check(where, property.PropertyType);
                        break;
                    case FieldInfo field when field.IsPublic || field.IsFamily:
                        Check(where, field.FieldType);
                        break;
                }
            }
        }
        Assert.Empty(offenders);

        void Check(string where, Type? type)
        {
            if (type is null)
                return;
            if (type.HasElementType)
            {
                Check(where, type.GetElementType());
                return;
            }
            if (type.IsGenericType)
            {
                foreach (var arg in type.GetGenericArguments())
                    Check(where, arg);
            }
            if (type.Assembly.GetName().Name == "SwAgent.Core")
                offenders.Add($"{where}: {type.FullName}");
        }
    }

    [Fact]
    public void Only_the_worker_sees_kit_internals()
    {
        var friends = KitAssembly.GetCustomAttributes<InternalsVisibleToAttribute>().Select(a => a.AssemblyName);
        Assert.Equal(["SwAgent.Host"], friends);
    }

    [Fact]
    public void Kit_version_is_the_assembly_version() =>
        Assert.Equal(new Version(0, 1, 0, 0), KitAssembly.GetName().Version);
}
