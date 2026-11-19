using System.Text.Json.Serialization;

namespace SwAgent.Shim;

/// <summary>Source-generated JSON metadata for the few values the shim serializes directly (AOT-safe).</summary>
[JsonSerializable(typeof(string))]
internal sealed partial class ShimJsonContext : JsonSerializerContext;
