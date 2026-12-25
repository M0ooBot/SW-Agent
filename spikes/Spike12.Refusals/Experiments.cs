using SwAgent.Spikes.Spike11;

namespace SwAgent.Spikes.Spike12;

/// <summary>The experiments of section 6, by their numbers there, in the order they are worth running.</summary>
internal sealed partial class Experiments(Probe p, Verdicts verdicts)
{
    public static readonly string[] Names =
        ["3a", "3b", "3d", "1a", "1b", "1c", "1in-context", "1derived", "1mirrored", "1d", "2a", "2b"];

    public Task Run(string name, bool hand) => name switch
    {
        "3a" => MatesOfSuppressed(),
        "3b" => SuppressOnlyOccurrence(),
        "3d" => StampDuringCapture(),
        "1a" => UnsavedPartInAssembly(hand),
        "1b" => VirtualPart(),
        "1c" => SameNameElsewhere(),
        "1in-context" => InContext(),
        "1derived" => Derived(),
        "1mirrored" => Mirrored(),
        "1d" => UnloadedDependencies(),
        "2a" => SuppressedFeatures(),
        "2b" => RolledBack(),
        _ => throw new ArgumentException($"Unknown experiment {name}."),
    };

    private string Folder(string name)
    {
        string folder = Path.Combine(p.Folder, name);
        Directory.CreateDirectory(folder);
        return folder;
    }
}
