using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace SwAgent.Host.Jobs;

/// <summary>
/// What an extension's compiled worker can open (SPEC/11 §4.1, SolidWorks 2024): the script scan of §6.1 item 8 for code that has
/// no source. It reads every assembly of the package as metadata, not only the entry asked for, so it errs toward refusing: a member
/// of a SolidWorks interop type that <see cref="UncheckedDocumentAccess.CanOpen"/> names, or, in an assembly that can call by
/// name (reflection or <c>dynamic</c>), a literal string that is exactly such a name. A name computed at run time is not seen.
/// </summary>
internal static class ExtensionOpenScan
{
    internal static string[] Find(string workerDirectory, IEnumerable<string> files)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            using var stream = File.OpenRead(Path.Combine(workerDirectory, file));
            using var image = new PEReader(stream);
            if (!image.HasMetadata)
                continue;
            var reader = image.GetMetadataReader();
            var lateBinding = false;
            foreach (var handle in reader.MemberReferences)
            {
                var member = reader.GetMemberReference(handle);
                var name = reader.GetString(member.Name);
                lateBinding |= name is "InvokeMember" or "GetMethod" or "GetMember";
                if (UncheckedDocumentAccess.CanOpen(name) && OfSolidWorks(reader, member.Parent))
                    found.Add(name);
            }
            // A literal name alone is data (a plan's operation may be called "NewPart"): it counts only in an assembly that can
            // call by name, through reflection or `dynamic`.
            if (!lateBinding)
                continue;
            // The user string heap: literals in the code.
            for (var handle = MetadataTokens.UserStringHandle(1); !handle.IsNil; handle = reader.GetNextHandle(handle))
            {
                var text = reader.GetUserString(handle);
                if (UncheckedDocumentAccess.CanOpen(text))
                    found.Add(text);
            }
        }
        return [.. found];
    }

    private static bool OfSolidWorks(MetadataReader reader, EntityHandle parent) => parent.Kind == HandleKind.TypeReference &&
        reader.GetString(reader.GetTypeReference((TypeReferenceHandle)parent).Namespace).StartsWith("SolidWorks.Interop", StringComparison.Ordinal);
}
