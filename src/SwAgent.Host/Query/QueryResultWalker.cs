using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SwAgent.Host.Query;

/// <summary>
/// A query's value that cannot be returned as JSON (SPEC/01 §8.2 'Run'): a type the walker does not
/// turn into data, a value that contains itself, one nested too deep, or one too large. The message
/// says what and where (<c>value[2].Missing</c>) and how to change the query; the runner reports it
/// as <c>query_failed</c>.
/// </summary>
internal sealed class QueryValueException : Exception
{
    public QueryValueException()
    {
    }

    public QueryValueException(string message)
        : base(message)
    {
    }

    public QueryValueException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What a <see cref="QueryResultWalker"/> may produce.</summary>
/// <param name="MaxDepth">How deep arrays and objects may nest. JSON readers on the way to the agent refuse 64 levels with the result's own envelope around the value, so 32 leaves room.</param>
/// <param name="MaxCharacters">About how many characters of JSON the value may take: the full result the worker writes and sends over its pipe (64 MiB frames, SPEC/01 §5.1) stays bounded.</param>
internal sealed record QueryResultLimits(int MaxDepth = 32, long MaxCharacters = 4_000_000)
{
    /// <summary>The worker's limits.</summary>
    public static QueryResultLimits Default { get; } = new();
}

/// <summary>
/// Turns a query's value into JSON (SPEC/01 §7.1, §8.2 'Run'; DESIGN.md §10.1, §11.1). It runs on
/// the STA thread inside <see cref="CompiledQuery.Execute{T}"/>'s materialisation, with the job's
/// Kit runtime installed, so lazy sequences that call <c>Kit.Read</c> while being enumerated still
/// find it, and inside the job's deadline (the cancellation is checked at every value).
/// <list type="bullet">
/// <item><c>null</c>, <see cref="bool"/>, numbers (NaN and infinities as the strings <c>"NaN"</c>, <c>"Infinity"</c>, <c>"-Infinity"</c>), <see cref="string"/>, <see cref="char"/>: as JSON;</item>
/// <item>enums: their name (<c>"Assembly"</c>); <see cref="SwPath"/>: rendered for the caller (<c>/mnt/c/…</c> for WSL); <see cref="Index"/>, <see cref="Range"/>: as C# writes them; a regex <see cref="Capture"/> (a match or group): its text;</item>
/// <item>dictionaries: an object, keys as text, in the dictionary's order; when a key is not a scalar or two keys read the same, an array of <c>{"Key", "Value"}</c> objects instead;</item>
/// <item>a grouping (<c>GroupBy</c>, <c>ToLookup</c>): <c>{"Key", "Items"}</c>; tuples: arrays, in element order; other sequences (not strings): arrays, materialised here;</item>
/// <item>anonymous types, the records <c>Kit.Read</c> returns (<see cref="DocInfo"/>, …) and <see cref="KeyValuePair{TKey, TValue}"/>: objects with their properties in declaration order, under their C# names;</item>
/// <item>anything else (a delegate, an exception, a <see cref="Regex"/>, a plain <see cref="object"/>, …): a <see cref="QueryValueException"/> naming the type and where it is.</item>
/// </list>
/// The walk is depth-capped (<see cref="QueryResultLimits.MaxDepth"/>, so it cannot overflow the
/// stack), detects a value that contains itself, and stops past <see cref="QueryResultLimits.MaxCharacters"/>.
/// The JSON holds plain values only: nothing in it refers to the query's types, so the query's
/// collectible context can unload. Nothing is cached across walks for the same reason.
/// </summary>
internal sealed class QueryResultWalker
{
    /// <summary>The records <c>Kit.Read</c> returns (SPEC/01 §8.1).</summary>
    private static readonly HashSet<Type> KitRecords =
    [
        typeof(DocInfo), typeof(DocHealthInfo), typeof(RebuildIssueInfo), typeof(RefInfo), typeof(FeatureInfo), typeof(PropInfo), typeof(ConfigInfo),
        typeof(MassPropertiesInfo), typeof(BoundingBoxInfo), typeof(PointMetres),
        typeof(Direction3), typeof(FaceAxis), typeof(FaceQuery), typeof(FaceGeometryInfo), typeof(BodyFaceInfo),
        typeof(CylindricalFaceInfo), typeof(PlanarFaceInfo), typeof(FaceSurfaceCount),
        typeof(ModelInfo), typeof(DimensionInfo), typeof(BodyInfo), typeof(ComponentInfo),
    ];

    private readonly CallerContext _caller;
    private readonly CancellationToken _cancel;
    private readonly QueryResultLimits _limits;
    private readonly bool _script;
    private readonly HashSet<object> _open = new(ReferenceEqualityComparer.Instance); // the containers being walked: a cycle comes back to one
    private readonly List<object> _path = []; // int (an index) or string (a property or key), for messages
    private readonly Dictionary<Type, TypeShape> _shapes = []; // this walk's only
    private long _characters;

    private QueryResultWalker(CallerContext caller, QueryResultLimits limits, CancellationToken cancel, bool script = false)
    {
        _caller = caller;
        _cancel = cancel;
        _script = script;
        _limits = limits;
    }

    /// <summary>The query's value as JSON.</summary>
    /// <param name="value">What the query returned.</param>
    /// <param name="caller">The job's caller: paths are rendered in its style.</param>
    /// <param name="cancel">The job's cancellation, checked as the walk goes.</param>
    /// <param name="limits">The limits; <see cref="QueryResultLimits.Default"/> when null.</param>
    /// <returns>The JSON value; null for JSON <c>null</c>.</returns>
    /// <exception cref="QueryValueException">The value, or a part of it, cannot be returned.</exception>
    /// <exception cref="OperationCanceledException">The job was cancelled.</exception>
    internal static JsonNode? ToJson(object? value, CallerContext caller, CancellationToken cancel, QueryResultLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return new QueryResultWalker(caller, limits ?? QueryResultLimits.Default, cancel).Walk(value, 0);
    }

    /// <summary>Captures an inert JSON copy of a trusted script's result.</summary>
    internal static JsonNode? CaptureScriptResult(object? value, CallerContext caller, CancellationToken cancel, QueryResultLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return new QueryResultWalker(caller, limits ?? QueryResultLimits.Default, cancel, script: true).Walk(value, 0);
    }

    private JsonNode? Walk(object? value, int depth)
    {
        _cancel.ThrowIfCancellationRequested();

        if (_script)
        {
            if (value is not null && Marshal.IsComObject(value))
                throw Refuse("is a COM object; return its plain data instead");
            if (value is JsonNode or JsonElement or JsonDocument)
                throw Refuse("is a JSON DOM value; return plain data such as a dictionary, list, or scalar instead");
        }
        if (Scalar(value) is { } scalar)
            return scalar.Node;

        var type = value!.GetType();
        switch (value)
        {
            case Delegate:
                throw Refuse($"is a function ({Describe(type)}); call it and return its result instead");
            case Exception exception:
                throw Refuse($"is an exception ({exception.GetType().FullName}); return its Message instead");
        }

        if (depth >= _limits.MaxDepth)
            throw Refuse($"is nested more than {_limits.MaxDepth} levels deep; return a flatter value");
        if (!type.IsValueType && !_open.Add(value))
            throw Refuse("contains itself (it is one of the values it is inside); return a value without the cycle");
        try
        {
            return Container(value, type, depth + 1);
        }
        finally
        {
            if (!type.IsValueType)
                _open.Remove(value);
        }
    }

    private JsonNode Container(object value, Type type, int depth)
    {
        if (value is IDictionary dictionary)
            return WalkDictionary(dictionary, depth);
        var shape = ShapeOf(type);
        if (shape.GenericDictionary)
            throw Refuse("is a generic-only dictionary; copy its entries to a Dictionary<string, T> before returning it");
        if (shape.GroupingKey is { } keyProperty)
            return WalkGrouping(value, keyProperty, depth);
        if (value is ITuple tuple)
        {
            var items = new JsonArray();
            for (var i = 0; i < tuple.Length; i++)
                Add(items, i, tuple[i], depth);
            return items;
        }
        if (value is IEnumerable sequence)
            return WalkSequence(sequence, depth);
        if (shape.Properties is { } properties)
            return WalkProperties(value, properties, depth);
        throw Refuse($"is a {Describe(type)}, which cannot be returned as JSON; return plain data (numbers, text, lists, Kit's records, anonymous objects) instead");
    }

    private JsonArray WalkSequence(IEnumerable sequence, int depth)
    {
        var items = new JsonArray();
        var index = 0;
        var enumerator = sequence.GetEnumerator();
        try
        {
            while (enumerator.MoveNext())
            {
                Add(items, index, enumerator.Current, depth);
                index++;
            }
        }
        finally
        {
            (enumerator as IDisposable)?.Dispose();
        }
        return items;
    }

    private JsonNode WalkDictionary(IDictionary dictionary, int depth)
    {
        // Read once: a key that is not a scalar, or two keys that read the same, make it a list of pairs.
        var entries = new List<(object Key, object? Value)>();
        var iterator = dictionary.GetEnumerator();
        try
        {
            while (iterator.MoveNext())
            {
                Spend(1);
                entries.Add((iterator.Key, iterator.Value));
            }
        }
        finally
        {
            (iterator as IDisposable)?.Dispose();
        }

        var names = new List<string>(entries.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, _) in entries)
        {
            if (KeyText(key) is not { } name || !seen.Add(name))
                return WalkPairs(entries, depth);
            names.Add(name);
        }

        var result = new JsonObject();
        for (var i = 0; i < entries.Count; i++)
        {
            Spend(names[i].Length + 3);
            _path.Add(names[i]);
            result.Add(names[i], Walk(entries[i].Value, depth));
            _path.RemoveAt(_path.Count - 1);
        }
        return result;
    }

    private JsonArray WalkPairs(List<(object Key, object? Value)> entries, int depth)
    {
        var pairs = new JsonArray();
        for (var i = 0; i < entries.Count; i++)
        {
            _path.Add(i);
            Spend(16);
            var pair = new JsonObject();
            _path.Add("Key");
            pair.Add("Key", Walk(entries[i].Key, depth + 1));
            _path[^1] = "Value";
            pair.Add("Value", Walk(entries[i].Value, depth + 1));
            _path.RemoveRange(_path.Count - 2, 2);
            pairs.Add(pair);
        }
        return pairs;
    }

    private JsonObject WalkGrouping(object grouping, PropertyInfo keyProperty, int depth)
    {
        var result = new JsonObject();
        Spend(16);
        _path.Add("Key");
        result.Add("Key", Walk(Get(keyProperty, grouping), depth));
        _path[^1] = "Items";
        result.Add("Items", WalkSequence((IEnumerable)grouping, depth + 1));
        _path.RemoveAt(_path.Count - 1);
        return result;
    }

    private JsonObject WalkProperties(object value, PropertyInfo[] properties, int depth)
    {
        var result = new JsonObject();
        foreach (var property in properties)
        {
            Spend(property.Name.Length + 3);
            _path.Add(property.Name);
            result.Add(property.Name, Walk(Get(property, value), depth));
            _path.RemoveAt(_path.Count - 1);
        }
        return result;
    }

    private void Add(JsonArray items, int index, object? item, int depth)
    {
        Spend(1);
        _path.Add(index);
        items.Add(Walk(item, depth));
        _path.RemoveAt(_path.Count - 1);
    }

    /// <summary>A value that is one JSON scalar, or null when <paramref name="value"/> is not one.</summary>
    private ScalarNode? Scalar(object? value)
    {
        JsonNode? node;
        switch (value)
        {
            case null:
                return Spent(null, 4);
            case string text:
                return Text(text);
            case char c:
                return Text(new string(c, 1));
            case bool b:
                return Spent(JsonValue.Create(b), 5);
            case SwPath path:
                return Text(path.ToString(_caller));
            case Enum e:
                return Text(e.ToString());
            case Capture capture:
                return Text(capture.Value);
            case Index or Range:
                return Text(value.ToString()!);
            case double d:
                return double.IsFinite(d) ? Spent(JsonValue.Create(d), 24) : NonFiniteValue(d);
            case float f:
                return float.IsFinite(f) ? Spent(JsonValue.Create(f), 16) : NonFiniteValue(f);
            case Half h:
                return Half.IsFinite(h) ? Spent(JsonValue.Create((double)h), 12) : NonFiniteValue((double)h);
            case decimal m:
                return Spent(JsonValue.Create(m), 32);
            case int or long or short or sbyte or byte or ushort or uint or ulong:
                node = value switch
                {
                    int i => JsonValue.Create(i),
                    long l => JsonValue.Create(l),
                    short s => JsonValue.Create(s),
                    sbyte sb => JsonValue.Create(sb),
                    byte by => JsonValue.Create(by),
                    ushort us => JsonValue.Create(us),
                    uint ui => JsonValue.Create(ui),
                    _ => JsonValue.Create((ulong)value),
                };
                return Spent(node, 20);
            case Int128 or UInt128 or BigInteger:
                var digits = ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture);
                Spend(digits.Length);
                return new ScalarNode(JsonNode.Parse(digits));
            case DateTime dateTime:
                return Text(dateTime.ToString("O", CultureInfo.InvariantCulture));
            case DateTimeOffset dateTimeOffset:
                return Text(dateTimeOffset.ToString("O", CultureInfo.InvariantCulture));
            case TimeSpan timeSpan:
                return Text(timeSpan.ToString("c", CultureInfo.InvariantCulture));
            case Guid guid:
                return Text(guid.ToString("D", CultureInfo.InvariantCulture));
            default:
                return null;
        }
    }

    private ScalarNode NonFiniteValue(double value)
    {
        if (_script)
            throw Refuse("is a nonfinite number");
        return Text(NonFinite(value));
    }

    private ScalarNode Text(string text)
    {
        Spend(text.Length + 2L);
        return new ScalarNode(JsonValue.Create(text));
    }

    private ScalarNode Spent(JsonNode? node, int size)
    {
        Spend(size);
        return new ScalarNode(node);
    }

    private void Spend(long characters)
    {
        _characters += characters;
        if (_characters > _limits.MaxCharacters)
        {
            throw Refuse(string.Create(CultureInfo.InvariantCulture,
                $"makes the result larger than about {_limits.MaxCharacters:N0} characters of JSON; return less (Take, Where, Select only the fields needed, Count)"));
        }
    }

    /// <summary>A dictionary key as a property name, or null when it is not a scalar.</summary>
    private string? KeyText(object key) => key switch
    {
        double d when _script && !double.IsFinite(d) => throw Refuse("contains a nonfinite dictionary key"),
        float f when _script && !float.IsFinite(f) => throw Refuse("contains a nonfinite dictionary key"),
        string text => text,
        char c => new string(c, 1),
        bool b => b ? "true" : "false",
        SwPath path => path.ToString(_caller),
        Enum e => e.ToString(),
        Guid guid => guid.ToString("D", CultureInfo.InvariantCulture),
        DateTime or DateTimeOffset => ((IFormattable)key).ToString("O", CultureInfo.InvariantCulture),
        int or long or short or sbyte or byte or ushort or uint or ulong or decimal or double or float or Int128 or UInt128 or BigInteger
            => ((IFormattable)key).ToString(null, CultureInfo.InvariantCulture),
        _ => null,
    };

    private QueryValueException Refuse(string what)
    {
        var where = new StringBuilder("value");
        foreach (var segment in _path)
        {
            if (segment is int index)
                where.Append('[').Append(index.ToString(CultureInfo.InvariantCulture)).Append(']');
            else if (segment is string name && IsIdentifier(name))
                where.Append('.').Append(name);
            else
                where.Append("[\"").Append(((string)segment).Replace("\"", "\\\"", StringComparison.Ordinal)).Append("\"]");
        }
        var contract = _script ? "script" : "query";
        return new QueryValueException($"The {contract}'s value cannot be returned: {where} {what}.");
    }

    private static object? Get(PropertyInfo property, object target)
    {
        try
        {
            return property.GetValue(target);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw; // unreachable
        }
    }

    /// <summary>What the walk needs to know of a type, worked out once per type and walk.</summary>
    private TypeShape ShapeOf(Type type)
    {
        if (_shapes.TryGetValue(type, out var shape))
            return shape;
        var groupingKey = GroupingKey(type);
        PropertyInfo[]? properties = null;
        if (groupingKey is null && (IsPlainData(type) || _script && IsScriptData(type)))
        {
            // Declaration order: metadata order within a type, base types first.
            properties = [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
                .OrderBy(p => InheritanceDepth(p.DeclaringType!))
                .ThenBy(p => p.MetadataToken)];
            if (_script && properties.Length == 0)
                properties = null;
        }
        var genericDictionary = _script && type.GetInterfaces().Any(IsGenericDictionary);
        shape = new TypeShape(groupingKey, properties, genericDictionary);
        _shapes.Add(type, shape);
        return shape;
    }

    /// <summary>
    /// Anonymous types, the records <c>Kit.Read</c> returns, and <see cref="KeyValuePair{TKey, TValue}"/>:
    /// plain data whose properties are its content. An explicit set: a Kit type added later is
    /// refused until it is listed here.
    /// </summary>
    private static bool IsPlainData(Type type) =>
        IsAnonymous(type)
        || KitRecords.Contains(type)
        || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>));

    private static bool IsScriptData(Type type) =>
        !type.IsImport && (type.IsClass || type.IsValueType)
        && type.Assembly != typeof(object).Assembly
        && !(type.Namespace is { } ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)
            || ns.StartsWith("SolidWorks.Interop.", StringComparison.Ordinal)));

    private static bool IsGenericDictionary(Type type)
    {
        if (!type.IsGenericType)
            return false;
        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>);
    }

    private static bool IsAnonymous(Type type) =>
        type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
        && type.Name.Contains("AnonymousType", StringComparison.Ordinal);

    /// <summary>The <c>Key</c> property of <see cref="System.Linq.IGrouping{TKey, TElement}"/>, when the type implements it.</summary>
    private static PropertyInfo? GroupingKey(Type type) =>
        type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IGrouping<,>))?.GetProperty("Key");

    private static int InheritanceDepth(Type type)
    {
        var depth = 0;
        for (var t = type.BaseType; t is not null; t = t.BaseType)
            depth++;
        return depth;
    }

    private static string NonFinite(double d) => double.IsNaN(d) ? "NaN" : d > 0 ? "Infinity" : "-Infinity";

    private static bool IsIdentifier(string name) =>
        name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_');

    /// <summary>A type's name as C# writes it: <c>List&lt;int&gt;</c>; an anonymous type as such.</summary>
    private static string Describe(Type type)
    {
        if (IsAnonymous(type))
            return "anonymous type";
        var name = type.FullName ?? type.Name;
        if (!type.IsGenericType)
            return name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        var plain = tick < 0 ? name : name[..tick];
        return plain + "<" + string.Join(", ", type.GetGenericArguments().Select(Describe)) + ">";
    }

    /// <summary>A scalar's JSON (null for JSON null), as distinct from "not a scalar".</summary>
    private sealed record ScalarNode(JsonNode? Node);

    /// <summary>A grouping's <c>Key</c> property, or the properties of plain data in order; neither for other types.</summary>
    private sealed record TypeShape(PropertyInfo? GroupingKey, PropertyInfo[]? Properties, bool GenericDictionary);
}
