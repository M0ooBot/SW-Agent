using System.Text.Json.Serialization;
using SwAgent.Core.Jobs;

namespace SwAgent.Core.Ipc;

/// <summary>Durable identity of the fixed service open-part STEP operation.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ServiceOpenStepProvenance(JobId JobId, string Revision)
{
    /// <summary>Checks that the operation identifies an assigned service job and an exact known revision.</summary>
    public void Validate()
    {
        // This validates recorded approval data, including service approvals issued on SP0 before qualification was centralized.
        if (JobId == default || Revision is not ("34.0.0" or "34.1.1"))
            throw new ArgumentException("The service-open STEP provenance is invalid.");
    }

    /// <summary>Checks the immutable relationship between this service job and its durable change.</summary>
    public bool Matches(string changeId, string ownerSessionId) =>
        JobId != default && changeId == "c_" + JobId.Value[2..] && ownerSessionId == "service:" + JobId.Value;

    /// <summary>Checks the originating durable change ID for a linked restore or recovery.</summary>
    public bool MatchesChange(string changeId) => JobId != default && changeId == "c_" + JobId.Value[2..];
}
