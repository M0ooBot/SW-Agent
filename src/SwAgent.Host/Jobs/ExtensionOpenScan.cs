using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace SwAgent.Host.Jobs;

/// <summary>
/// What an extension's compiled worker can open (SPEC/11 §4.1, SolidWorks 2024): the script scan of §6.1 item 8 for code that has
/// no source. It is a guard against ordinary code, not against code that hides a call. It reads every assembly of the package as
/// metadata, not only the entry asked for, so it errs toward refusing. It reports a member that
/// <see cref="UncheckedDocumentAccess.CanOpen"/> names when the package calls it on a SolidWorks interop type, declares it on an
/// embedded or imported COM interface, or holds its name as a literal string. A literal such as "NewPart", which is also an ordinary
/// word of a plan, counts only when some assembly of the package can call by name (reflection or <c>dynamic</c>).
/// </summary>
internal static partial class ExtensionOpenScan
{
    // Names that are hardly ever data.
    [GeneratedRegex(@"\AI?(?:OpenDoc\w*|OpenModelConfiguration\w*|LoadFile\d*|CloseAndReopen\d*|Reload\w*|NewDocument\d*|RunMacro\d*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Telling();

    internal static string[] Find(string workerDirectory, IEnumerable<string> files)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var ordinaryLiterals = new List<string>();
        var lateBinding = false;
        foreach (var file in files)
        {
            using var stream = File.OpenRead(Path.Combine(workerDirectory, file));
            using var image = new PEReader(stream);
            if (!image.HasMetadata)
                continue;
            var reader = image.GetMetadataReader();
            foreach (var handle in reader.MemberReferences)
            {
                var member = reader.GetMemberReference(handle);
                var name = reader.GetString(member.Name);
                lateBinding |= name is "InvokeMember" or "GetMethod" or "GetMethods" or "GetMember" or "GetMembers";
                if (UncheckedDocumentAccess.CanOpen(name) && OfSolidWorks(reader, member.Parent))
                    found.Add(name);
            }
            // Embedded interop types and hand-written COM imports: the member is defined here, not referenced.
            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                if ((type.Attributes & TypeAttributes.Import) == 0 && !IsInterop(reader.GetString(type.Namespace)))
                    continue;
                foreach (var method in type.GetMethods())
                {
                    var name = reader.GetString(reader.GetMethodDefinition(method).Name);
                    if (UncheckedDocumentAccess.CanOpen(name))
                        found.Add(name);
                }
            }
            // The user string heap: literals in the code.
            for (var handle = MetadataTokens.UserStringHandle(1); !handle.IsNil; handle = reader.GetNextHandle(handle))
            {
                var text = reader.GetUserString(handle);
                if (UncheckedDocumentAccess.CanOpen(text))
                {
                    if (Telling().IsMatch(text))
                        found.Add(text);
                    else
                        ordinaryLiterals.Add(text);
                }
            }
        }
        if (lateBinding)
            found.UnionWith(ordinaryLiterals);
        return [.. found];
    }

    private static bool OfSolidWorks(MetadataReader reader, EntityHandle parent) => parent.Kind == HandleKind.TypeReference &&
        IsInterop(reader.GetString(reader.GetTypeReference((TypeReferenceHandle)parent).Namespace));

    private static bool IsInterop(string space) => space.StartsWith("SolidWorks.Interop", StringComparison.Ordinal);
}
