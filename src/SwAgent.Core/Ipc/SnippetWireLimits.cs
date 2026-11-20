namespace SwAgent.Core.Ipc;

/// <summary>Limits script-controlled text before it can enter the worker outbox.</summary>
public static class SnippetWireLimits
{
    /// <summary>Ordinary findings per job. Diagnostic and overflow slots are additional.</summary>
    public const int Findings = 12;

    /// <summary>Maximum findings on the terminal envelope, including reserved diagnoses.</summary>
    public const int MaxFindings = Findings + 8;

    /// <summary>Maximum characters in a finding's path.</summary>
    public const int PathLength = 512;

    /// <summary>Maximum characters in a finding's detail.</summary>
    public const int DetailLength = 512;

    /// <summary>Clip a field and mark omitted text.</summary>
    public static string Clip(string? value, int length) => value is null ? string.Empty :
        value.Length <= length ? value : value[..(length - 1)] + "…";
}
