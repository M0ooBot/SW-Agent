using SwAgent.Core.Jobs;
using SwAgent.Core.Paths;

namespace SwAgent.Core.Ipc;

/// <summary>Checks used by the messages' Validate methods; each failure is an <see cref="IpcProtocolException"/>.</summary>
internal static class Wire
{
    public static void Require(bool condition, string message)
    {
        if (!condition)
            throw new IpcProtocolException(message);
    }

    public static void Defined<TEnum>(TEnum value, string field)
        where TEnum : struct, Enum =>
        Require(Enum.IsDefined(value), $"{field}: {value} is not a defined {typeof(TEnum).Name}.");

    public static void Assigned(JobId jobId, string message) =>
        Require(jobId != default, $"{message}: jobId is missing.");

    public static void Caller(CallerInfo caller, string field)
    {
        Defined(caller.Kind, field + ".kind");
        try
        {
            caller.Validate();
        }
        catch (ArgumentException ex)
        {
            throw new IpcProtocolException($"{field}: {ex.Message}", ex);
        }
    }
}
