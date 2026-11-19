using System.Globalization;
using System.IO;
using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Core.Jobs;

namespace SwAgent.Bridge.Slots;

/// <summary>
/// A slot's in-flight marker, <c>&lt;data root&gt;\inflight\&lt;slot&gt;.json</c> (SPEC/02 §4.1): written (temp file and
/// move) before the bridge sends <c>run</c> while the slot is attached to a SolidWorks, <c>{jobId, swPid, swStart,
/// at}</c>; deleted when the job's result arrives or its worker has been recovered. A bridge that starts and finds
/// one whose SolidWorks (that process id <b>with that start time</b>) still runs was killed or crashed during a job:
/// that slot's first worker starts recovering for it, so it does not wait out the dead call against its start
/// timeout. Writing and deleting never throw: a marker that cannot be kept is logged.
/// </summary>
/// <param name="path">The marker file (<see cref="DataRoot.InflightPath(SlotId)"/>).</param>
/// <param name="log">The bridge log.</param>
internal sealed class InflightMarker(string path, IBridgeLog log)
{
    /// <summary>The marker file.</summary>
    public string Path { get; } = path;

    /// <summary>Records the job about to be sent.</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="instance">The SolidWorks the slot is attached to.</param>
    /// <param name="at">Now.</param>
    public void Write(JobId jobId, InstanceRef instance, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var bytes = System.Text.Encoding.UTF8.GetBytes(new System.Text.Json.Nodes.JsonObject
        {
            ["jobId"] = jobId.Value,
            ["swPid"] = instance.Pid,
            ["swStart"] = instance.Start.ToString("O", CultureInfo.InvariantCulture),
            ["at"] = at.ToString("O", CultureInfo.InvariantCulture),
        }.ToJsonString());
        try
        {
            AtomicFile.Write(Path, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("inflight.notWritten", $"{Path}: {ex.Message}");
        }
    }

    /// <summary>Removes the marker, if there is one (none, nor an <c>inflight\</c> folder, is nothing to delete).</summary>
    public void Delete()
    {
        try
        {
            File.Delete(Path); // no error when the file is not there
        }
        catch (DirectoryNotFoundException)
        {
            // No inflight folder yet (a fresh data root): no marker either.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Event("inflight.notDeleted", $"{Path}: {ex.Message}");
        }
    }

    /// <summary>
    /// At bridge start: the SolidWorks a job of the previous bridge was running in, when its marker is there and that
    /// process still runs (or cannot be told apart from running); the marker is deleted either way. A marker whose
    /// SolidWorks is gone, or that cannot be read, is ignored.
    /// </summary>
    /// <param name="isRunning">Whether a process with that id and start time runs (null: cannot tell).</param>
    /// <returns>The instance the first worker recovers for, or null.</returns>
    public (int Pid, DateTimeOffset Start)? TakeAtStart(Func<int, DateTimeOffset, bool?> isRunning)
    {
        ArgumentNullException.ThrowIfNull(isRunning);
        if (!File.Exists(Path))
            return null;
        (int Pid, DateTimeOffset Start, string Job)? found = null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path));
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("swPid", out var pid) && pid.ValueKind == JsonValueKind.Number && pid.TryGetInt32(out var swPid) && swPid > 0
                && root.TryGetProperty("swStart", out var start) && start.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(start.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var swStart))
            {
                found = (swPid, swStart, root.TryGetProperty("jobId", out var job) && job.ValueKind == JsonValueKind.String ? job.GetString()! : "?");
            }
            else
            {
                log.Event("inflight.unreadable", $"{Path}: not an in-flight marker; ignored");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Event("inflight.unreadable", $"{Path}: {ex.Message}; ignored");
        }

        (int, DateTimeOffset)? recover = null;
        if (found is { } marker)
        {
            if (isRunning(marker.Pid, marker.Start) == false)
            {
                log.Event("inflight.stale", $"job {marker.Job} was in flight for SolidWorks PID {marker.Pid}, which no longer runs; nothing to wait for");
            }
            else
            {
                log.Event("inflight.found", $"job {marker.Job} was in flight for SolidWorks PID {marker.Pid} when the previous bridge ended: the first worker starts recovering");
                recover = (marker.Pid, marker.Start);
            }
        }
        Delete();
        return recover;
    }
}
