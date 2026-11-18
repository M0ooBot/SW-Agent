namespace SwAgent.Internal;

/// <summary>
/// An argument Kit or the worker itself refused (a relative path, a file that is not a SolidWorks
/// document, an unknown configuration, a tool argument). The worker reports exactly these as
/// <c>invalid_argument</c>; an <see cref="ArgumentException"/> from anywhere else (SolidWorks'
/// own <c>E_INVALIDARG</c>, which the interop raises as one) is not the caller's argument at fault.
/// </summary>
internal sealed class KitArgumentException : ArgumentException
{
    public KitArgumentException()
    {
    }

    public KitArgumentException(string message)
        : base(message)
    {
    }

    public KitArgumentException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public KitArgumentException(string message, string? paramName)
        : base(message, paramName)
    {
    }

    public KitArgumentException(string message, string? paramName, Exception innerException)
        : base(message, paramName, innerException)
    {
    }
}

/// <summary>
/// A file the caller named that does not exist, as Kit found by looking (reported as
/// <c>invalid_argument</c>); a <see cref="FileNotFoundException"/> raised by the interop for a
/// SolidWorks HRESULT is not.
/// </summary>
internal sealed class KitFileNotFoundException : FileNotFoundException
{
    public KitFileNotFoundException()
    {
    }

    public KitFileNotFoundException(string message)
        : base(message)
    {
    }

    public KitFileNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public KitFileNotFoundException(string message, string? fileName)
        : base(message, fileName)
    {
    }
}
