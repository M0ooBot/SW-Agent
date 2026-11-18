using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SwAgent.Core.Jobs;

/// <summary>
/// A job id: <c>j_</c> followed by a ULID (26 Crockford base-32 characters: a 48-bit millisecond
/// timestamp, then 80 random bits), so ids sort by creation time (SPEC/01 §5.3).
/// </summary>
[JsonConverter(typeof(JobIdJsonConverter))]
public readonly record struct JobId
{
    /// <summary>The prefix every job id starts with.</summary>
    public const string Prefix = "j_";

    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int UlidLength = 26;

    private readonly string? _value;

    private JobId(string value) => _value = value;

    /// <summary>The id as text; throws for <c>default(JobId)</c>.</summary>
    public string Value => _value ?? throw new InvalidOperationException("This JobId was never assigned.");

    /// <summary>The creation time encoded in the id (millisecond precision, UTC).</summary>
    public DateTimeOffset Timestamp
    {
        get
        {
            var ulid = Decode(Value.AsSpan(Prefix.Length));
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(ulid >> 80));
        }
    }

    /// <summary>A new id for the current time.</summary>
    /// <returns>The id.</returns>
    public static JobId New()
    {
        Span<byte> random = stackalloc byte[10];
        RandomNumberGenerator.Fill(random);
        return Create(DateTimeOffset.UtcNow, random);
    }

    /// <summary>An id from a given time and 10 random bytes (for tests and reproducible ids).</summary>
    /// <param name="time">The creation time; must be within the ULID range (from 1970).</param>
    /// <param name="random">Exactly 10 bytes.</param>
    /// <returns>The id.</returns>
    public static JobId Create(DateTimeOffset time, ReadOnlySpan<byte> random)
    {
        if (random.Length != 10)
            throw new ArgumentException("A ULID has exactly 10 random bytes.", nameof(random));
        var ms = time.ToUnixTimeMilliseconds();
        if (ms < 0 || ms >= 1L << 48)
            throw new ArgumentOutOfRangeException(nameof(time), time, "Outside the ULID time range.");

        var value = (UInt128)(ulong)ms << 80;
        for (var i = 0; i < 10; i++)
            value |= (UInt128)random[i] << (8 * (9 - i));

        Span<char> chars = stackalloc char[Prefix.Length + UlidLength];
        Prefix.AsSpan().CopyTo(chars);
        for (var i = chars.Length - 1; i >= Prefix.Length; i--)
        {
            chars[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }
        return new JobId(chars.ToString());
    }

    /// <summary>Parses a job id in its canonical form (<c>j_</c> and 26 upper-case Crockford characters).</summary>
    /// <param name="text">The text.</param>
    /// <param name="id">The id, when valid.</param>
    /// <returns>Whether the text is a valid job id.</returns>
    public static bool TryParse([NotNullWhen(true)] string? text, out JobId id)
    {
        id = default;
        if (text is null || text.Length != Prefix.Length + UlidLength || !text.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var ulid = text.AsSpan(Prefix.Length);
        if (ulid[0] > '7')
            return false; // the first character holds only the top 3 of 128 bits
        foreach (var c in ulid)
        {
            if (Alphabet.IndexOf(c, StringComparison.Ordinal) < 0)
                return false;
        }
        id = new JobId(text);
        return true;
    }

    /// <summary>Parses a job id.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The id.</returns>
    /// <exception cref="FormatException">The text is not a job id.</exception>
    public static JobId Parse(string text) =>
        TryParse(text, out var id) ? id : throw new FormatException($"'{text}' is not a job id (j_ followed by a ULID).");

    /// <inheritdoc/>
    public override string ToString() => _value ?? string.Empty;

    private static UInt128 Decode(ReadOnlySpan<char> ulid)
    {
        UInt128 value = 0;
        foreach (var c in ulid)
            value = (value << 5) | (uint)Alphabet.IndexOf(c, StringComparison.Ordinal);
        return value;
    }
}

/// <summary>Writes a <see cref="JobId"/> as its string and reads it back, refusing malformed ids.</summary>
public sealed class JobIdJsonConverter : JsonConverter<JobId>
{
    /// <inheritdoc/>
    public override JobId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString();
        return JobId.TryParse(text, out var id) ? id : throw new JsonException($"'{text}' is not a job id.");
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, JobId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Value);
    }
}
