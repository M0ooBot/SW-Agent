using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SwAgent.Core.Extensions;
using SwAgent.Extensions;
using SwAgent.Host.Jobs;
using Xunit;

namespace SwAgent.Host.Tests.Jobs;

public sealed class ExtensionLibraryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sw-agent-extensions-").FullName;

    [Fact]
    public void Metadata_preflight_pins_bytes_without_initializing_the_module()
    {
        string directory = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        string marker = Path.Combine(_root, "initialized.txt");
        var invocation = BuildLibrary(directory, 1, marker);
        var files = WorkerLibraryFiles.Resolve(invocation);
        Assert.False(File.Exists(marker));
        Assert.Equal(files.Keys, WorkerLibraryFiles.Resolve(invocation with { Type = "Tests.Inherited" }).Keys);
        Assert.Throws<IOException>(() => WorkerLibraryFiles.Resolve(invocation with { Type = "Tests.Missing" }));
        var path = Path.Combine(directory, invocation.Assembly);
        var original = File.ReadAllBytes(path);
        File.AppendAllText(path, "tampered");
        var error = Assert.Throws<IOException>(() => WorkerLibraryFiles.Resolve(invocation));
        Assert.Contains(invocation.Assembly, error.Message, StringComparison.Ordinal);
        File.WriteAllBytes(path, original);

        var loader = new ExtensionJobRunner.ExtensionLoadContext(invocation, files);
        var assembly = loader.EntryAssembly();
        Assert.Equal("1.0.0.0", ReadDependency(assembly));
        Assert.True(File.Exists(marker));
        Assert.Throws<FileLoadException>(() => loader.RequireSameLibrary(invocation with { Version = "2.0.0" }));
        Assert.Throws<FileLoadException>(() => loader.RequireSameLibrary(invocation with { Digest = new string('b', 64) }));
    }

    [Fact]
    public void Dependencies_load_from_each_package_and_are_rechecked_on_first_use()
    {
        string first = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        string second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        string third = Directory.CreateDirectory(Path.Combine(_root, "third")).FullName;
        var one = BuildLibrary(first, 1);
        var two = BuildLibrary(second, 2);
        var swapped = BuildLibrary(third, 3);
        var firstLoader = new ExtensionJobRunner.ExtensionLoadContext(one, WorkerLibraryFiles.Resolve(one));
        var secondLoader = new ExtensionJobRunner.ExtensionLoadContext(two, WorkerLibraryFiles.Resolve(two));
        Assert.Equal("1.0.0.0", ReadDependency(firstLoader.EntryAssembly()));
        Assert.Equal("2.0.0.0", ReadDependency(secondLoader.EntryAssembly()));
        Assert.True(WorkerLibraryFiles.IsShared("System.Text.Json"));
        Assert.False(WorkerLibraryFiles.IsShared("Microsoft.CodeAnalysis.CSharp"));
        Assert.Same(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(
            firstLoader.LoadFromAssemblyName(typeof(IExtensionJob).Assembly.GetName())));
        Assert.Throws<FileNotFoundException>(() => firstLoader.LoadFromAssemblyName(new AssemblyName("Missing.ExtensionAssembly")));

        var swappedLoader = new ExtensionJobRunner.ExtensionLoadContext(swapped, WorkerLibraryFiles.Resolve(swapped));
        var entry = swappedLoader.EntryAssembly();
        File.Copy(Path.Combine(second, "Private.Library.dll"), Path.Combine(third, "Private.Library.dll"), overwrite: true);
        var failure = Assert.Throws<TargetInvocationException>(() => ReadDependency(entry));
        Assert.Contains("Private.Library", failure.InnerException!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_native_images_and_shared_assembly_names()
    {
        var invocation = BuildLibrary(_root, 1);
        var shadow = Path.Combine(_root, "SwAgent.Kit.dll");
        File.Copy(Path.Combine(_root, invocation.Assembly), shadow);
        Assert.Contains("SwAgent.Kit.dll", Assert.Throws<IOException>(() => WorkerLibraryFiles.Resolve(
            invocation with { WorkerHashes = WorkerLibraryFiles.Capture(_root) })).Message, StringComparison.Ordinal);
        File.Delete(shadow);
        File.WriteAllText(Path.Combine(_root, "Native.dll"), "not a managed PE file");
        Assert.Contains("Native.dll", Assert.Throws<IOException>(() => WorkerLibraryFiles.Resolve(
            invocation with { WorkerHashes = WorkerLibraryFiles.Capture(_root) })).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_very_large_failure_result_is_capped_before_it_can_reach_the_worker_pipe()
    {
        var invocation = BuildLibrary(_root, 1);
        var report = JsonSerializer.SerializeToElement(new { result = new string('x', 64 * 1024) });
        var error = new ExtensionExecutionException(invocation, new InvalidOperationException("bad job"), report);
        Assert.Contains("bad job", error.Message, StringComparison.Ordinal);
        Assert.True(error.Result!.Value.GetProperty("truncated").GetBoolean());
    }

    private static string ReadDependency(Assembly assembly) =>
        (string)assembly.GetType("Tests.Entry", throwOnError: true)!.GetMethod("Dependency")!.Invoke(null, null)!;

    private static ExtensionInvocation BuildLibrary(string directory, int version, string? marker = null)
    {
        var dependency = Path.Combine(directory, "Private.Library.dll");
        Compile(dependency, $$"""
            using SwAgent.Extensions;
            [assembly: System.Reflection.AssemblyVersion("{{version}}.0.0.0")]
            public interface ISubJob : IExtensionJob { }
            public abstract class BaseJob<T> : ISubJob
            {
                public void Run(ExtensionJobContext ctx) { }
            }
            public static class PrivateLibrary
            {
                public static string Version() => typeof(PrivateLibrary).Assembly.GetName().Version!.ToString();
            }
            """, MetadataReference.CreateFromFile(typeof(IExtensionJob).Assembly.Location));
        var entryAssembly = Path.Combine(directory, "Entry.dll");
        var initializer = marker is null ? "" : $$"""
            internal static class Marker
            {
                [System.Runtime.CompilerServices.ModuleInitializer]
                internal static void Init() => System.IO.File.WriteAllText({{JsonSerializer.Serialize(marker)}}, "ran");
            }
            """;
        Compile(entryAssembly, $$"""
            using SwAgent.Extensions;
            namespace Tests;
            {{initializer}}
            public sealed class Inherited : BaseJob<int> { }
            public sealed class Entry : IExtensionJob
            {
                public void Run(ExtensionJobContext ctx) { }
                public static string Dependency() => PrivateLibrary.Version();
            }
            """, MetadataReference.CreateFromFile(dependency),
            MetadataReference.CreateFromFile(typeof(IExtensionJob).Assembly.Location));
        var job = JsonSerializer.SerializeToElement(new { });
        return new("test", "Test extension", "1.0.0", new string('a', 64), "unknown", "entry", "Tests.Entry",
            directory, "Entry.dll", WorkerLibraryFiles.Capture(directory), job, ExtensionInvocation.HashJob(job), [], false, []);
    }

    private static void Compile(string file, string source, params MetadataReference[] dependencies)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => !string.Equals(path, typeof(IExtensionJob).Assembly.Location, StringComparison.OrdinalIgnoreCase))
            .Select(path => MetadataReference.CreateFromFile(path));
        using var stream = File.Create(file);
        var result = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(file), [CSharpSyntaxTree.ParseText(source)],
                references.Concat(dependencies), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .Emit(stream);
        Assert.True(result.Success, string.Join(System.Environment.NewLine, result.Diagnostics));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
