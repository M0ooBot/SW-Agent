using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>
/// Source-generated JSON metadata for the pipe messages (AOT-safe; no reflection). camelCase
/// properties, enums as strings, nulls omitted, constructor parameters without defaults required.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    AllowOutOfOrderMetadataProperties = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(IpcMessage))]
[JsonSerializable(typeof(AgentHello))]
[JsonSerializable(typeof(HelloReply))]
internal sealed partial class IpcJsonContext : JsonSerializerContext;
