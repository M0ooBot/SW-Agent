namespace SwAgent.Host.Documents;

/// <summary>
/// A read would open a file that an open assembly holds as a lightweight component: opening it resolves the component, and the change
/// outlives the close (SPEC/11 S0d). The read is refused before any open (<c>scope.read-lightweight</c>, <c>preflight_failed</c>).
/// </summary>
internal sealed class LightweightComponentException : InvalidOperationException
{
    public LightweightComponentException()
    {
    }

    public LightweightComponentException(string message)
        : base(message)
    {
    }

    public LightweightComponentException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>The refusal for <paramref name="file"/>, held lightweight by <paramref name="holder"/>; <paramref name="target"/> when it is a dependency of the target.</summary>
    /// <param name="file">The lightweight component's file.</param>
    /// <param name="holder">The assembly that holds it.</param>
    /// <param name="target">The document the read would open, when it is not the file itself.</param>
    /// <returns>The exception.</returns>
    internal static LightweightComponentException For(string file, string holder, string? target = null) => new(target is null
        ? $"'{file}' is loaded lightweight in '{holder}'. Opening its file would resolve that component and change the assembly, so SW-Agent does not read it that way."
        : $"'{target}' depends on '{file}', which is loaded lightweight in '{holder}'. Opening '{target}' would resolve that component and change the assembly, so SW-Agent does not open it.");
}
