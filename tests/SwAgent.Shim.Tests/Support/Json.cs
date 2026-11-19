using System.Text;
using System.Text.Json;

namespace SwAgent.Shim.Tests.Support;

/// <summary>Parsing test output.</summary>
internal static class Json
{
    public static JsonElement Parse(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public static JsonElement Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));
}
