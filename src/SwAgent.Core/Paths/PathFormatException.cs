namespace SwAgent.Core.Paths;

/// <summary>A path was refused: relative, malformed, or a form the caller cannot use (DESIGN.md §9).</summary>
public sealed class PathFormatException : FormatException
{
    /// <summary>Creates the exception.</summary>
    public PathFormatException()
    {
    }

    /// <summary>Creates the exception with a message that says what was wrong.</summary>
    /// <param name="message">What was wrong, naming the path.</param>
    public PathFormatException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    /// <param name="message">What was wrong, naming the path.</param>
    /// <param name="innerException">The cause.</param>
    public PathFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
