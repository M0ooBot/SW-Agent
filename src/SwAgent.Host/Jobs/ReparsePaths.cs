using SwAgent.Core.Ipc;
using SwAgent.Core.Paths;
using SwAgent.Core.Safety;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>
/// The final path and file identity of a model path that goes through a reparse point (SPEC/11 §6.7 item 2,
/// <see cref="SafetyRules.ProofPathReparse"/>): a junction, a symbolic link or a cloud-synced folder.
/// </summary>
/// <param name="Declared">The path SolidWorks and the agent use.</param>
/// <param name="Final">The path the declared one resolves to, through which the worker reads, pins and observes the file.</param>
/// <param name="Identity">The volume serial and file ID of the file.</param>
internal sealed record ReparseIdentity(string Declared, string Final, WriteFileIdentity Identity);

/// <summary>Resolves and re-checks model paths that go through reparse points.</summary>
internal static class ReparsePaths
{
    // Cloud placeholder attributes (winnt.h): FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_RECALL_ON_OPEN and
    // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS. Reading a file that has them downloads it first.
    private const FileAttributes NotHydrated = (FileAttributes)0x1000 | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    /// <summary>The nearest component of a path, the path itself included, that is a reparse point; null when none is.</summary>
    /// <param name="path">A fully qualified path.</param>
    /// <returns>The reparse point, or null.</returns>
    /// <remarks>
    /// A hydrated cloud files entry (OneDrive and similar, <see cref="ReparseTags.IsCloud"/>) is not counted: its reparse point does
    /// not redirect the name, and its content is on the device, so the path is ordinary. An entry that is not hydrated still
    /// counts, and <see cref="RequireHydrated"/> refuses it.
    /// </remarks>
    internal static string? Through(string path) => Through(path, current => (File.GetAttributes(current), ReparseTags.Read(current)));

    /// <summary>As <see cref="Through(string)"/>, with the attribute and tag reader given (for tests).</summary>
    /// <param name="path">A fully qualified path.</param>
    /// <param name="probe">Reads a component's attributes and reparse tag.</param>
    /// <returns>The reparse point, or null.</returns>
    internal static string? Through(string path, Func<string, (FileAttributes Attributes, uint? Tag)> probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        for (var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); current is not null;
             current = Path.GetDirectoryName(current))
        {
            if (Path.GetDirectoryName(current) is null)
                return null; // the volume root
            try
            {
                var (attributes, tag) = probe(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0 &&
                    !(tag is { } cloud && ReparseTags.IsCloud(cloud) && (attributes & NotHydrated) == 0))
                    return current;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// Resolves a model path for a route with the reparse relaxed path. A path without a reparse point resolves as before
    /// (<see cref="WritePreflight.ResolveDeclaredPath"/>). A path through one becomes a waiver of
    /// <see cref="SafetyRules.ProofPathReparse"/> when the request allows it, with the final path and the file's volume serial and
    /// file ID recorded, or refuses. An un-hydrated cloud placeholder refuses in every mode.
    /// </summary>
    /// <param name="path">The declared path.</param>
    /// <param name="role">What the path is, for messages.</param>
    /// <param name="waivers">The preflight's waivers.</param>
    /// <returns>The identity when the path goes through a reparse point, or null when it resolved as an ordinary path.</returns>
    internal static ReparseIdentity? Resolve(string path, string role, WaiverCollector waivers)
    {
        var final = WritePreflight.Resolve(path);
        var declared = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var reparse = Through(declared);
        if (reparse is null)
        {
            _ = WritePreflight.ResolveDeclaredPath(path, role);
            return null;
        }
        RequireHydrated(declared, final);
        var message = $"{role} '{declared}' goes through the reparse point '{reparse}' and resolves to '{final}'. " +
            "The file was identified by volume serial and file ID before preflight and is checked again before and after the save. " +
            "A junction swapped while SolidWorks saves is caught only after the save, when the file ID no longer matches.";
        if (!waivers.TryWaive(SafetyRules.ProofPathReparse, [declared], message))
            throw SafetyRules.Attach(new IOException($"{role} '{path}' resolves through the reparse point '{reparse}' to '{final}'."),
                SafetyRules.ProofPathReparse);
        // The final path must itself be ordinary: the worker pins, copies and observes the file through it.
        if (Through(final) is { } nested)
            throw SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(new IOException(
                $"{role} '{path}' resolves to '{final}', which still goes through the reparse point '{nested}'."), SafetyRules.ProofPathReparse));
        var identity = FileObjectIdentity.Read(final);
        return new(declared, final, new(identity.Volume, identity.Low, identity.High));
    }

    /// <summary>
    /// Re-checks a reparse identity after the act (SPEC/11 §6.7 item 2): the declared path must still resolve to the same final
    /// path and the same file. A difference fails the change as <see cref="SafetyRules.FloorPathIdentity"/>.
    /// </summary>
    /// <param name="before">The identity preflight recorded.</param>
    internal static void RequireSame(ReparseIdentity before)
    {
        ArgumentNullException.ThrowIfNull(before);
        var final = WritePreflight.Resolve(before.Declared);
        var identity = FileObjectIdentity.Read(before.Final);
        if (!PathIdentity.Comparer.Equals(final, before.Final) || new WriteFileIdentity(identity.Volume, identity.Low, identity.High) != before.Identity)
            throw SafetyRules.Attach(new IOException(
                    $"'{before.Declared}' no longer resolves to the same file: it was '{before.Final}' and now resolves to '{final}' with another volume serial or file ID."),
                SafetyRules.FloorPathIdentity);
    }

    /// <summary>
    /// Refuses a cloud placeholder that is not on the device (OneDrive Files On-Demand): reading it would download it, and its
    /// identity and contents are not stable until it is. The next step asks the user to keep it on the device.
    /// </summary>
    /// <param name="paths">The paths to check.</param>
    internal static void RequireHydrated(params string[] paths)
    {
        foreach (var path in paths)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            if ((attributes & NotHydrated) != 0)
                throw SafetyRules.MarkNoRelaxedPath(SafetyRules.Attach(new IOException(
                    $"'{path}' is an online-only cloud file that is not on this device. In the cloud storage app (OneDrive, Dropbox, " +
                    "Google Drive or similar), make its folder always available offline, for example 'Always keep on this device', " +
                    "wait for the download to finish, then submit the request again."),
                    SafetyRules.ProofPathReparse));
        }
    }
}
