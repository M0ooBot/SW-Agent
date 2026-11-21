using System.Text.Json;
using SwAgent.Core;
using SwAgent.Core.Ipc;
using SwAgent.Win32.Files;

namespace SwAgent.Host.Jobs;

/// <summary>Persists the last native proof per member before another member can act.</summary>
internal sealed class PairedStandaloneProgress(OutputDirectory directory, PairedStandaloneWriteRequest request, string seal)
{
    private const string ProgressLeaf = "paired-standalone-progress.json";
    private readonly Member[] _members = request.Plan.Current.Select((part, index) =>
        new Member(index == 0 ? request.Plan.Scope.Edit.First.Target : request.Plan.Scope.Edit.Second.Target,
            "original", new(part.ContentSha256, part.Metres, part.Dirty), null)).ToArray();

    private sealed record Member(string Path, string LastVerified, PairedStandaloneModelState Model, string? InFlight);

    internal void Prepare() => Write("prepared");

    internal void Attempt(int index, bool compensating)
    {
        _members[index] = _members[index] with { InFlight = compensating ? "compensating" : "applying" };
        Write("running");
    }

    internal void Witness(int index, PairedStandaloneRestore.Observed verified, bool compensating)
    {
        if (!verified.BodyVerified || verified.Disk != request.Plan.Current[index].Disk)
            throw new IOException("The paired progress checkpoint requires an exact native endpoint.");
        _members[index] = _members[index] with
        {
            LastVerified = compensating ? "original" : "expected",
            Model = verified.Model,
            InFlight = null,
        };
        Write("running");
    }

    internal void VerifyPair() => Write("verified");

    private void Write(string phase)
    {
        directory.RequireCurrent();
        AtomicFile.Write(Path.Combine(directory.Path, ProgressLeaf),
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.ChangeId,
                request.PlanHash,
                request.Plan.Scope.Instance,
                ManifestSha256 = seal,
                Phase = phase,
                Members = _members,
            }, JsonSerializerOptions.Web), flushToDisk: true);
        directory.RequireCurrent();
    }
}
