using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Ipc;

/// <summary>
/// Reads an optional JSON value so that a property set to <c>null</c> is a present
/// <see cref="JsonElement"/> of kind <see cref="JsonValueKind.Null"/>, and only an absent property
/// is a C# <see langword="null"/>. A query may return <c>null</c>; that must not look like "no value".
/// </summary>
internal sealed class PresentJsonElementConverter : JsonConverter<JsonElement?>
{
    public override bool HandleNull => true;

    public override JsonElement? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonElement.ParseValue(ref reader);

    public override void Write(Utf8JsonWriter writer, JsonElement? value, JsonSerializerOptions options)
    {
        if (value is { } element)
            element.WriteTo(writer);
        else
            writer.WriteNullValue();
    }
}
