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
    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Assembly KitAssembly = typeof(Kit).Assembly;

    [Fact]
    public void Public_surface_uses_no_core_type()
    {
        var offenders = new List<string>();
        foreach (var type in KitAssembly.GetExportedTypes())
        {
            var name = type.FullName!;
            Check(name + " (base)", type.BaseType, offenders);
            foreach (var i in type.GetInterfaces())
                Check(name + " (interface)", i, offenders);
            CheckGenericParameters(name, type.IsGenericTypeDefinition ? type.GetGenericArguments() : [], offenders);
            foreach (var attribute in type.CustomAttributes)
                Check(name + " (attribute)", attribute.AttributeType, offenders);

            // Every method reachable from outside the assembly: ordinary methods, constructors,
            // operators, and the accessors of properties, indexers and events (so setter-only and
            // protected-internal accessors, and event handler types, are covered too).
            foreach (var method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
            {
                if (!IsVisible(method))
                    continue;
                var where = name + "." + method.Name;
                if (method is MethodInfo m)
                {
                    Check(where + " (return)", m.ReturnType, offenders);
                    CheckGenericParameters(where, m.IsGenericMethodDefinition ? m.GetGenericArguments() : [], offenders);
                }
                foreach (var p in method.GetParameters())
                    Check(where + " (" + p.Name + ")", p.ParameterType, offenders);
            }

            foreach (var property in type.GetProperties(Declared))
            {
                if (property.GetMethod is { } get && IsVisible(get) || property.SetMethod is { } set && IsVisible(set))
                    Check(name + "." + property.Name, property.PropertyType, offenders);
            }

            foreach (var e in type.GetEvents(Declared))
            {
                if (e.AddMethod is { } add && IsVisible(add))
                    Check(name + "." + e.Name, e.EventHandlerType, offenders);
            }

            foreach (var field in type.GetFields(Declared))
            {
                if (field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly)
                    Check(name + "." + field.Name, field.FieldType, offenders);
            }
        }
        Assert.Empty(offenders);
    }

    [Fact]
    public void Surface_check_sees_a_core_type_in_every_position()
    {
        // The check itself must catch each kind of member it claims to cover.
        var offenders = new List<string>();
        Check("probe", typeof(List<Core.Paths.CallerInfo>), offenders);
        Check("probe", typeof(Core.Paths.CallerInfo[]), offenders);
        Check("probe", typeof(Func<Core.Jobs.JobId>), offenders);
        Check("probe", typeof(Core.Jobs.JobId).MakeByRefType(), offenders);
        Assert.Equal(4, offenders.Count);
    }

    [Fact]
    public void Only_the_worker_sees_kit_internals()
    {
        var friends = KitAssembly.GetCustomAttributes<InternalsVisibleToAttribute>().Select(a => a.AssemblyName);
        Assert.Equal(["SwAgent.Host"], friends);
    }

    [Fact]
    public void Kit_version_is_the_assembly_version() =>
        Assert.Equal(new Version(0, 10, 0, 0), KitAssembly.GetName().Version);

    private static bool IsVisible(MethodBase method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    private static void CheckGenericParameters(string where, Type[] parameters, List<string> offenders)
    {
        foreach (var parameter in parameters)
        {
            foreach (var constraint in parameter.GetGenericParameterConstraints())
                Check(where + " (constraint on " + parameter.Name + ")", constraint, offenders);
        }
    }

    private static void Check(string where, Type? type, List<string> offenders)
    {
        if (type is null || type.IsGenericParameter)
            return;
        if (type.HasElementType)
        {
            Check(where, type.GetElementType(), offenders);
            return;
        }
        if (type.IsGenericType)
        {
            foreach (var arg in type.GetGenericArguments())
                Check(where, arg, offenders);
        }
        if (type.Assembly.GetName().Name == "SwAgent.Core")
            offenders.Add($"{where}: {type.FullName}");
    }
}
