using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SwAgent.Core.Ipc;
using Xunit;

namespace SwAgent.Core.Tests.Ipc;

/// <summary>
/// The pipe context omits nulls and requires every constructor parameter without a default, so a nullable one that is not
/// marked to be written always cannot be read back when it is null (a drawing's configuration).
/// </summary>
public sealed class RequiredNullableContractTests
{
    [Fact]
    public void Every_required_nullable_property_is_written_when_null()
    {
        var context = Context();
        var pending = new Queue<Type>(ContextType().GetCustomAttributesData().Where(attribute => attribute.AttributeType == typeof(JsonSerializableAttribute))
            .Select(attribute => (Type)attribute.ConstructorArguments[0].Value!));
        var seen = new HashSet<Type>();
        var broken = new List<string>();
        while (pending.TryDequeue(out var type))
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (!seen.Add(type))
                continue;
            var info = context.GetTypeInfo(type);
            Assert.NotNull(info);
            if (info.ElementType is { } element)
                pending.Enqueue(element);
            foreach (var derived in info.PolymorphismOptions?.DerivedTypes ?? [])
                pending.Enqueue(derived.DerivedType);
            if (info.Kind != JsonTypeInfoKind.Object)
                continue;
            foreach (var property in info.Properties)
            {
                pending.Enqueue(property.PropertyType);
                if (property.AssociatedParameter is { HasDefaultValue: false, IsMemberInitializer: false, IsNullable: true } &&
                    type.GetProperty(property.AssociatedParameter.Name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                        ?.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Never })
                    broken.Add($"{type.Name}.{property.AssociatedParameter.Name}");
            }
        }
        Assert.Contains(typeof(AgentDocumentState), seen);
        Assert.True(broken.Count == 0, "Not written when null:\n" + string.Join("\n", broken.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void A_drawing_without_a_configuration_is_read_back()
    {
        var drawing = new AgentDocumentState("document:" + new string('d', 32), "", "Draw1 - Sheet1", null, true, 1, 3, true);
        var artifact = new AgentDocumentArtifact("artifact:" + new string('a', 32), "c_01M94WR4QPB5WRQMK53ZA9QY14", drawing);
        var context = Context();

        var json = JsonSerializer.Serialize(artifact, typeof(AgentDocumentArtifact), context);

        Assert.Equal(artifact, JsonSerializer.Deserialize(json, typeof(AgentDocumentArtifact), context));
    }

    [Fact]
    public void A_copy_manifest_with_an_unhashed_output_file_is_read_old_or_new()
    {
        var copies = new UnrestrictedCopies("c_01M94WR4QPB5WRQMK53ZA9QY14", [], [], false, [],
            Output: [new("big.STEP", UnrestrictedCopies.OutputHashLimitBytes + 1, new(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc), null)]);
        var written = Encoding.UTF8.GetString(copies.ToUtf8());
        // Manifests written before the fix left the null hash out.
        var old = written.Replace(",\"sha256\":null", "", StringComparison.Ordinal);

        Assert.NotEqual(written, old);
        Assert.Null(Assert.Single(UnrestrictedCopies.Parse(Encoding.UTF8.GetBytes(written)).Output!).Sha256);
        Assert.Null(Assert.Single(UnrestrictedCopies.Parse(Encoding.UTF8.GetBytes(old)).Output!).Sha256);
    }

    private static JsonSerializerContext Context() => (JsonSerializerContext)ContextType()
        .GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    private static Type ContextType() =>
        typeof(IpcMessage).Assembly.GetType("SwAgent.Core.Ipc.IpcJsonContext", throwOnError: true)!;
}
