#if DEBUG
using SwAgent.Core.Ipc;

namespace SwAgent.Host.Jobs;

internal sealed partial class AgentWriteAct
{
    private void TraceFixtureCreation(string stage)
    {
        if (_plan.Route == AgentWritePlan.CreateAssembly &&
            _plan.Request.Purpose.StartsWith("U2 assembly ", StringComparison.Ordinal) &&
            Path.GetFileName(data.Root).StartsWith("SwAgentData-e3saveset", StringComparison.Ordinal))
            checkpointPhase?.Invoke("U2 assembly fixture: " + stage);
    }
}
#endif
