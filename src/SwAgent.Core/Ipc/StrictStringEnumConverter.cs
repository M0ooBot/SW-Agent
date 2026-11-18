using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>
/// Enums on the wire are names only: integers (and numeric strings) are refused, so a peer cannot
/// send a value the enum does not define. Names come from <see cref="JsonStringEnumMemberNameAttribute"/>
/// or the member name.
/// </summary>
/// <typeparam name="TEnum">The enum.</typeparam>
public sealed class StrictStringEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(namingPolicy: null, allowIntegerValues: false)
    where TEnum : struct, Enum;
