namespace SwAgent.Core.Ipc;

/// <summary>The declared parameter names and application preference for a scoped file script.</summary>
public sealed record WriteScriptRoles(string Targets, bool SingleTarget, string? Output = null, int? StepProtocol = null)
{
    internal void Validate(bool native, bool batch, params string[] reserved)
    {
        if (!IsName(Targets) || reserved.Contains(Targets, StringComparer.Ordinal) ||
            (SingleTarget && batch) ||
            (native ? Output is not null || StepProtocol is not null :
                Output is null || !IsName(Output) || Targets == Output || reserved.Contains(Output, StringComparer.Ordinal) ||
                StepProtocol is not (null or 214)))
            throw new ArgumentException("The scoped file script has invalid parameter roles or STEP preferences.");
    }

    internal static bool IsName(string? value) => value is { Length: > 0 and <= 150 } &&
        (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
}
