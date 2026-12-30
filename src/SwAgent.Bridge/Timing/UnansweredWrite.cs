using System.Text.Json;
using SwAgent.Bridge.Jobs;
using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Timing;

/// <summary>
/// The route of a write job the worker gave no timing for (killed, or died): as the worker would have named it, so the timing
/// report can count such writes beside the ones it has phases for. Without them its medians would understate the slowest writes.
/// </summary>
internal static class UnansweredWrite
{
    /// <summary>The route, or null when the job is not a write that reached the worker.</summary>
    internal static string? Route(Job job)
    {
        var request = job.Request;
        if (request.Durable is null || job.DispatchedAt is null)
            return null;
        return request.Tool switch
        {
            AgentWriteRequest.Tool => "agent-v1/preflight",
            AgentWriteActRequest.Tool => ActRoute(request.Payload),
            UnrestrictedSnippetRequest.Tool => "unrestricted/preflight",
            UnrestrictedSnippetActRequest.Tool => "unrestricted",
            AgentDocumentTools.CleanupPreflight => "cleanup/preflight",
            AgentDocumentTools.CleanupAct => "cleanup",
            var tool => tool,
        };
    }

    private static string ActRoute(JsonElement payload)
    {
        try
        {
            return "agent-v1/" + AgentWriteActRequest.Parse(payload).Plan.Route;
        }
        catch (Exception error) when (error is ArgumentException or JsonException or InvalidOperationException)
        {
            return "agent-v1";
        }
    }
}
