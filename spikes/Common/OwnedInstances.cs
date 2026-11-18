using System.Diagnostics;
using System.Text.Json;

namespace SwAgent.Spikes;

/// <summary>
/// A SolidWorks instance the harness started: its PID, and what pins that PID to the one process (start time and
/// image path), so a reused PID is never mistaken for it.
/// </summary>
public sealed record OwnedInstance(
    int Pid,
    long StartTimeUtcTicks,
    string ImagePath,
    int VersionYear,
    int HarnessPid,
    string RunId,
    DateTime RecordedUtc,
    long FrameHwnd);

/// <summary>Thrown when anything asks the harness to touch a SolidWorks it did not start.</summary>
public sealed class NotStartedByHarnessException(int pid, string reason)
    : InvalidOperationException($"SolidWorks PID {pid} was not started by the spike harness ({reason}); refusing to touch it.")
{
    public int Pid { get; } = pid;
}

/// <summary>
/// The record of which SolidWorks processes the harness started, shared by the parent and its worker children
/// through files in <see cref="SpikePaths.OwnedFolder"/>. Only <see cref="SwSession.Start"/> writes a record; every
/// operation that touches an instance (attach, stop, dialogs) goes through <see cref="Require"/> first, which checks
/// that the PID still is the very process that was started (start time and image path), not a reused PID.
/// </summary>
public static class OwnedInstances
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static string PathOf(int pid) => Path.Combine(SpikePaths.OwnedFolder, $"{pid}.json");

    internal static void Record(OwnedInstance instance)
    {
        Directory.CreateDirectory(SpikePaths.OwnedFolder);
        string path = PathOf(instance.Pid);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(instance, Options));
        File.Move(tmp, path, overwrite: true);
    }

    internal static void Remove(int pid)
    {
        try { File.Delete(PathOf(pid)); }
        catch (IOException) { }
    }

    /// <summary>The verified record for <paramref name="pid"/>, or an exception saying why it is not ours.</summary>
    public static OwnedInstance Require(int pid)
    {
        if (!TryVerify(pid, out var why)) throw new NotStartedByHarnessException(pid, why);
        return Read(pid) ?? throw new NotStartedByHarnessException(pid, "its record vanished");
    }

    /// <summary>Whether <paramref name="pid"/> is a live process the harness started; <paramref name="why"/> says
    /// why not.</summary>
    public static bool TryVerify(int pid, out string why)
    {
        var record = Read(pid);
        if (record is null)
        {
            why = "no harness record for this PID";
            return false;
        }

        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException)
        {
            Remove(pid);
            why = "the process it recorded has exited";
            return false;
        }

        using (process)
        {
            long? start = ProcessInfo.StartTimeUtcTicks(process);
            string? image = ProcessInfo.ImagePath(pid);
            if (start != record.StartTimeUtcTicks || !string.Equals(image, record.ImagePath, StringComparison.OrdinalIgnoreCase))
            {
                Remove(pid);
                why = "the PID now belongs to another process (start time or image differs)";
                return false;
            }
        }
        why = "";
        return true;
    }

    /// <summary>Every record whose process is still the one recorded. Stale records are deleted.</summary>
    public static IReadOnlyList<OwnedInstance> Live()
    {
        if (!Directory.Exists(SpikePaths.OwnedFolder)) return [];
        var live = new List<OwnedInstance>();
        foreach (var file in Directory.GetFiles(SpikePaths.OwnedFolder, "*.json"))
        {
            if (int.TryParse(Path.GetFileNameWithoutExtension(file), out int pid) && TryVerify(pid, out _))
                live.Add(Read(pid)!);
        }
        return live;
    }

    internal static OwnedInstance? Read(int pid)
    {
        string path = PathOf(pid);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<OwnedInstance>(File.ReadAllText(path)); }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
    }
}
