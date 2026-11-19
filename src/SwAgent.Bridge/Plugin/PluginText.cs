using System.IO;
using System.Text;

namespace SwAgent.Bridge.Plugin;

/// <summary>Text files of the generated plugin: UTF-8 without a byte-order mark, LF line ends (SPEC/01 §11: the WSL scripts need both).</summary>
internal static class PluginText
{
    /// <summary>UTF-8 that writes no byte-order mark and throws on invalid bytes.</summary>
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Writes <paramref name="text"/> with each CRLF written as LF, as tools/lib/install.ps1's <c>Write-TextFile</c> did.</summary>
    /// <param name="path">The file (replaced).</param>
    /// <param name="text">The text.</param>
    public static void WriteFile(string path, string text) =>
        File.WriteAllText(path, text.Replace("\r\n", "\n", StringComparison.Ordinal), Utf8NoBom);

    /// <summary>Reads a UTF-8 text file that must not start with a byte-order mark, decoding strictly.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The text.</returns>
    /// <exception cref="PluginGenerationException">The file starts with a byte-order mark or is not UTF-8.</exception>
    public static string ReadFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            throw new PluginGenerationException($"{path} starts with a byte order mark.");
        try
        {
            return Utf8NoBom.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new PluginGenerationException($"{path} is not valid UTF-8 ({ex.Message}).", ex);
        }
    }
}

/// <summary>The plugin cannot be generated: a source, <c>generate.json</c> or the package is not as expected. The message says which file and why.</summary>
internal sealed class PluginGenerationException : Exception
{
    public PluginGenerationException(string message)
        : base(message)
    {
    }

    public PluginGenerationException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>A plugin folder exists without the ownership marker, so the generator leaves it alone (SPEC/03 §15).</summary>
internal sealed class PluginFolderNotOwnedException : IOException
{
    public PluginFolderNotOwnedException(string path)
        : base($"{path} exists and was not created by SW-Agent (no {PluginFolders.MarkerFileName} in it); it is left alone. Move it away and generate the plugin again.")
    {
        Path = path;
    }

    /// <summary>The folder.</summary>
    public string Path { get; }
}
