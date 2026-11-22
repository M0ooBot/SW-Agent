using SwAgent.Core.Ipc;

namespace SwAgent.Bridge.Timing;

internal sealed record CallObservation(MonitorCall Call, string? Effect, int OriginalResultCharacters, long? TurnKey = null);

internal sealed record ObservedCallFlags(IReadOnlyList<MonitorFlag> Flags, IReadOnlyList<string> Hints);
