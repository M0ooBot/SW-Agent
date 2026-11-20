using System.IO;

namespace SwAgent.Bridge.Knowledge;

/// <summary>Bound disk input before allocating or parsing it. Lock and access failures remain transient I/O.</summary>
internal static class KnowledgeFiles
{
    internal const int MaxJsonBytes = 16 << 20;

    internal static byte[] Read(string path, long limit)
    {
        using var stream = File.OpenRead(path);
        return Read(stream, stream.Length, limit, Path.GetFileName(path));
    }

    internal static byte[] Read(Stream stream, long length, long limit, string name)
    {
        if (length > limit || length > Array.MaxLength)
            throw new KnowledgePackageException($"'{name}' exceeds the {limit}-byte limit.");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new KnowledgePackageException($"'{name}' exceeds its declared length.");
        return bytes;
    }
}
