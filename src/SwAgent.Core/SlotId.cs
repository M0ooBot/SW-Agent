using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core;

/// <summary>
/// An instance slot (SPEC/02 §3.1, DESIGN.md §4.1): one SolidWorks the bridge serves and everything that
/// serves it, its worker, queue, journal file and instance choice. The product has a <see cref="User"/>
/// slot and an internal <see cref="Study"/> slot. Debug builds can add <c>test-&lt;n&gt;</c> slots
/// (<c>--test-slots</c>). On the wire and on command lines the slot is represented by its name.
/// </summary>
[JsonConverter(typeof(SlotIdJsonConverter))]
public readonly record struct SlotId
{
    private const string TestPrefix = "test-";

    private SlotId(string value) => Value = value;

    /// <summary>The slot that serves the user's own SolidWorks.</summary>
    public static SlotId User { get; } = new("user");

    /// <summary>The bridge-owned SolidWorks study slot.</summary>
    public static SlotId Study { get; } = new("study");

    /// <summary>The slot's name: <c>user</c>, <c>study</c>, or <c>test-&lt;n&gt;</c>; null for the default value, which is not a slot.</summary>
    public string Value { get; }

    /// <summary>Whether this is a Debug-only test slot.</summary>
    public bool IsTest => Value is not null && Value.StartsWith(TestPrefix, StringComparison.Ordinal);

    /// <summary>The test slot <c>test-&lt;n&gt;</c>.</summary>
    /// <param name="number">Its number, 1 or more.</param>
    /// <returns>The slot.</returns>
    public static SlotId Test(int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        return new(TestPrefix + number.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Reads a slot name.</summary>
    /// <param name="text">The name.</param>
    /// <param name="slot">The slot, when the name is valid.</param>
    /// <returns>True for <c>user</c>, <c>study</c>, and <c>test-&lt;n&gt;</c> with n a positive whole number written without leading zeros.</returns>
    public static bool TryParse(string? text, out SlotId slot)
    {
        slot = default;
        if (text == User.Value)
        {
            slot = User;
            return true;
        }
        if (text == Study.Value)
        {
            slot = Study;
            return true;
        }
        if (text is null || !text.StartsWith(TestPrefix, StringComparison.Ordinal))
            return false;
        var digits = text.AsSpan(TestPrefix.Length);
        if (digits.IsEmpty || digits[0] == '0' || digits.ContainsAnyExceptInRange('0', '9')
            || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return false;
        slot = Test(number);
        return true;
    }

    /// <summary>Reads a slot name.</summary>
    /// <param name="text">The name.</param>
    /// <returns>The slot.</returns>
    /// <exception cref="FormatException">The name is not a slot's.</exception>
    public static SlotId Parse(string text) =>
        TryParse(text, out var slot) ? slot : throw new FormatException($"'{text}' is not an instance slot (user, study, or test-<n>).");

    /// <inheritdoc/>
    public override string ToString() => Value ?? string.Empty;
}

/// <summary>A <see cref="SlotId"/> as its name; an unknown name is refused.</summary>
public sealed class SlotIdJsonConverter : JsonConverter<SlotId>
{
    /// <inheritdoc/>
    public override SlotId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && SlotId.TryParse(reader.GetString(), out var slot)
            ? slot
            : throw new JsonException("An instance slot is a string: user, study, or test-<n>.");

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, SlotId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (value.Value is null)
            throw new JsonException("The default SlotId is not a slot.");
        writer.WriteStringValue(value.Value);
    }
}
