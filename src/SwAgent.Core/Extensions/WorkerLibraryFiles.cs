using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace SwAgent.Core.Extensions;

/// <summary>Inspects package files as metadata without executing them.</summary>
public static class WorkerLibraryFiles
{
    private static readonly Lazy<HashSet<string>> FrameworkNames = new(ReadFrameworkNames);

    private static HashSet<string> ReadFrameworkNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mscorlib", "netstandard", "System.Private.CoreLib" };
        var depsFiles = (string?)AppContext.GetData("APP_CONTEXT_DEPS_FILES") ?? "";
        foreach (var file in depsFiles.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!File.Exists(file))
                continue;
            using var deps = JsonDocument.Parse(File.ReadAllBytes(file));
            var root = deps.RootElement;
            var target = root.GetProperty("runtimeTarget").GetProperty("name").GetString()!;
            if (!root.GetProperty("targets").TryGetProperty(target, out var packages))
                continue;
            foreach (var package in packages.EnumerateObject())
            {
                var name = package.Name.StartsWith("runtimepack.", StringComparison.Ordinal) ? package.Name["runtimepack.".Length..] : package.Name;
                if ((name.StartsWith("Microsoft.NETCore.App.Runtime.", StringComparison.Ordinal) ||
                     name.StartsWith("Microsoft.WindowsDesktop.App.Runtime.", StringComparison.Ordinal)) &&
                    package.Value.TryGetProperty("runtime", out var assemblies))
                {
                    foreach (var assembly in assemblies.EnumerateObject())
                        names.Add(Path.GetFileNameWithoutExtension(assembly.Name));
                }
            }
        }
        return names;
    }

    /// <summary>Whether this identity must be served only from the default context.</summary>
    public static bool IsShared(string name) => FrameworkNames.Value.Contains(name) ||
        name.Equals("SwAgent.Kit", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("SwAgent.Extensions", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("SolidWorks.Interop.", StringComparison.OrdinalIgnoreCase);

    /// <summary>Captures byte hashes for a development worker folder.</summary>
    public static Dictionary<string, string> Capture(string directory) => Enumerate(directory)
        .ToDictionary(path => path, path => Hash(File.ReadAllBytes(Path.Combine(directory, path))), StringComparer.OrdinalIgnoreCase);

    /// <summary>Checks the complete inventory and reads the declared entry type from metadata.</summary>
    public static Dictionary<string, string> Resolve(ExtensionInvocation invocation) => Resolve(invocation, [invocation.Type]);

    /// <summary>Checks the inventory and every entry type in the package's entry assembly.</summary>
    public static Dictionary<string, string> Resolve(ExtensionInvocation invocation, IEnumerable<string> entryTypes)
    {
        invocation.Validate();
        var inventory = Enumerate(invocation.WorkerDirectory);
        var expected = invocation.WorkerHashes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (inventory.FirstOrDefault(file => !expected.Contains(file)) is { } unexpected)
            throw new IOException($"Unexpected worker file '{unexpected}'.");
        var resolver = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var metadata = new Dictionary<string, PEReader>(StringComparer.OrdinalIgnoreCase);
        try
        {
            MetadataReader? entry = null;
            foreach (var file in expected)
            {
                var image = ReadChecked(invocation, file);
                using var stream = new MemoryStream(image, writable: false);
                PEReader? owner = null;
                try
                {
                    owner = new PEReader(stream, PEStreamOptions.PrefetchMetadata);
                    if (!owner.HasMetadata || owner.PEHeaders.CorHeader is not { } header ||
                        (header.Flags & CorFlags.ILOnly) == 0 ||
                        (header.Flags & (CorFlags.NativeEntryPoint | CorFlags.Requires32Bit)) != 0)
                        throw new IOException($"Worker file '{file}' must be a managed IL assembly.");
                    var reader = owner.GetMetadataReader();
                    if (!reader.IsAssembly)
                        throw new IOException($"Worker file '{file}' is missing an assembly manifest.");
                    var name = reader.GetString(reader.GetAssemblyDefinition().Name);
                    if (IsShared(name) || IsShared(Path.GetFileNameWithoutExtension(file)) || !resolver.TryAdd(name, file))
                        throw new IOException($"Worker file '{file}' shadows a shared or duplicate assembly identity '{name}'.");
                    metadata.Add(name, owner);
                    owner = null; // Reader remains available for cross-assembly inheritance checks.
                    if (file.Equals(invocation.Assembly, StringComparison.OrdinalIgnoreCase))
                        entry = reader;
                }
                catch (BadImageFormatException error)
                {
                    throw new IOException($"Invalid managed assembly '{file}'.", error);
                }
                finally { owner?.Dispose(); }
            }
            try
            {
                foreach (var type in entryTypes.Distinct(StringComparer.Ordinal))
                    RequireEntry(entry!, type, invocation.Assembly, metadata);
            }
            catch (BadImageFormatException error)
            {
                throw new IOException($"Invalid entry metadata in worker assembly '{invocation.Assembly}'.", error);
            }
            return resolver;
        }
        finally
        {
            foreach (var reader in metadata.Values)
                reader.Dispose();
        }
    }

    /// <summary>Reads once and returns the same bytes that passed the hash check.</summary>
    public static byte[] ReadChecked(ExtensionInvocation invocation, string file)
    {
        if (!ExtensionInvocation.ValidWorkerPath(file) || !invocation.WorkerHashes.TryGetValue(file, out var expected))
            throw new IOException($"Worker file '{file}' is not in the accepted inventory.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(invocation.WorkerDirectory));
        var path = Path.GetFullPath(Path.Combine(directory, file));
        CheckOrdinaryPath(path, directory);
        var image = File.ReadAllBytes(path);
        if (!string.Equals(Hash(image), expected, StringComparison.Ordinal))
            throw new IOException($"Worker file '{file}' does not match the recorded SHA-256.");
        return image;
    }

    private static HashSet<string> Enumerate(string directory)
    {
        CheckOrdinaryPath(directory, directory);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Visit(directory);
        return paths;

        void Visit(string root)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(root))
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Worker path '{path}' is a reparse point.");
                if (attributes.HasFlag(FileAttributes.Directory))
                    Visit(path);
                else
                {
                    var relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
                    if (!ExtensionInvocation.ValidWorkerPath(relative) || !paths.Add(relative))
                        throw new IOException($"Invalid or duplicate worker file '{relative}'.");
                }
            }
        }
    }

    private static void CheckOrdinaryPath(string path, string workerRoot)
    {
        // The profile or reviewed development folder may live behind a junction.
        // The worker tree itself may not contain a reparse point.
        for (string? part = path; !string.IsNullOrEmpty(part); part = Path.GetDirectoryName(part))
        {
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Worker path '{part}' is a reparse point.");
            if (part.Equals(workerRoot, StringComparison.OrdinalIgnoreCase))
                return;
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void RequireEntry(MetadataReader metadata, string typeName, string file,
        IReadOnlyDictionary<string, PEReader> assemblies)
    {
        foreach (var handle in metadata.TypeDefinitions)
        {
            var entry = metadata.GetTypeDefinition(handle);
            if (!string.Equals(FullName(metadata, handle), typeName, StringComparison.Ordinal))
                continue;
            if ((entry.Attributes & (TypeAttributes.Abstract | TypeAttributes.Interface)) == 0 &&
                IsPublic(metadata, handle) && entry.GetGenericParameters().Count == 0 &&
                HasPublicConstructor(metadata, entry) && ImplementsJob(metadata, handle, assemblies))
                return;
            break;
        }
        throw new IOException($"Worker assembly '{file}' does not declare a constructible IExtensionJob named '{typeName}'.");
    }

    private static bool ImplementsJob(MetadataReader reader, TypeDefinitionHandle entry,
        IReadOnlyDictionary<string, PEReader> assemblies)
    {
        var pending = new Stack<(MetadataReader Reader, EntityHandle Handle)>();
        var visited = new HashSet<(MetadataReader, EntityHandle)>();
        pending.Push((reader, entry));
        while (pending.TryPop(out var node))
        {
            if (node.Handle.IsNil || !visited.Add(node))
                continue;
            var metadata = node.Reader;
            switch (node.Handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    var type = metadata.GetTypeDefinition((TypeDefinitionHandle)node.Handle);
                    pending.Push((metadata, type.BaseType));
                    foreach (var implemented in type.GetInterfaceImplementations())
                        pending.Push((metadata, metadata.GetInterfaceImplementation(implemented).Interface));
                    break;
                case HandleKind.TypeReference:
                    var (scope, name) = ReferenceName(metadata, (TypeReferenceHandle)node.Handle);
                    if (scope.Kind == HandleKind.AssemblyReference)
                    {
                        var assembly = metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
                        if (assembly == "SwAgent.Extensions" && name == "SwAgent.Extensions.IExtensionJob")
                            return true;
                        if (!assemblies.TryGetValue(assembly, out var dependency))
                            break;
                        metadata = dependency.GetMetadataReader();
                    }
                    else if (scope.Kind != HandleKind.ModuleDefinition)
                        break;
                    foreach (var definition in metadata.TypeDefinitions)
                    {
                        if (FullName(metadata, definition) != name)
                            continue;
                        pending.Push((metadata, definition));
                        break;
                    }
                    break;
                case HandleKind.TypeSpecification:
                    var specification = metadata.GetTypeSpecification((TypeSpecificationHandle)node.Handle);
                    var signature = metadata.GetBlobReader(specification.Signature);
                    if (signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeInstance &&
                        signature.ReadSignatureTypeCode() == SignatureTypeCode.TypeHandle)
                        pending.Push((metadata, signature.ReadTypeHandle()));
                    break;
            }
        }
        return false;
    }

    private static (EntityHandle Scope, string Name) ReferenceName(MetadataReader metadata, TypeReferenceHandle handle)
    {
        var names = new Stack<string>();
        var visited = new HashSet<TypeReferenceHandle>();
        while (visited.Add(handle))
        {
            var reference = metadata.GetTypeReference(handle);
            names.Push(metadata.GetString(reference.Name));
            if (reference.ResolutionScope.Kind != HandleKind.TypeReference)
                return (reference.ResolutionScope, QualifiedName(metadata.GetString(reference.Namespace), names));
            handle = (TypeReferenceHandle)reference.ResolutionScope;
        }
        throw new BadImageFormatException("Cyclic nested type reference.");
    }

    private static string FullName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var names = new Stack<string>();
        var visited = new HashSet<TypeDefinitionHandle>();
        while (visited.Add(handle))
        {
            var type = metadata.GetTypeDefinition(handle);
            names.Push(metadata.GetString(type.Name));
            if (!type.IsNested)
                return QualifiedName(metadata.GetString(type.Namespace), names);
            handle = type.GetDeclaringType();
        }
        throw new BadImageFormatException("Cyclic nested type definition.");
    }

    private static string QualifiedName(string nameSpace, IEnumerable<string> names)
    {
        var nested = string.Join('+', names);
        return nameSpace.Length == 0 ? nested : nameSpace + "." + nested;
    }

    private static bool IsPublic(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        // FullName has already checked this declaring-type chain for cycles.
        while (!handle.IsNil)
        {
            var type = metadata.GetTypeDefinition(handle);
            var expected = type.IsNested ? TypeAttributes.NestedPublic : TypeAttributes.Public;
            if ((type.Attributes & TypeAttributes.VisibilityMask) != expected)
                return false;
            handle = type.GetDeclaringType();
        }
        return true;
    }

    private static bool HasPublicConstructor(MetadataReader metadata, TypeDefinition type) =>
        type.GetMethods().Any(handle =>
        {
            var method = metadata.GetMethodDefinition(handle);
            var signature = metadata.GetBlobReader(method.Signature);
            return (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                metadata.StringComparer.Equals(method.Name, ".ctor") &&
                signature.ReadSignatureHeader().IsInstance && signature.ReadCompressedInteger() == 0;
        });
}
