using System.Buffers.Binary;
using System.Drawing;
using SwAgent.Bridge.Tray;
using Xunit;

namespace SwAgent.Bridge.Tests.Tray;

/// <summary>
/// SW-Agent's icon (Tray/SwAgent.ico, drawn by tools/make-bridge-icon.ps1): built into the bridge with every size Windows
/// asks for, loaded for the tray, and the executable's icon too; the amber node at its centre tells it from the stock icon.
/// </summary>
public sealed class TrayIconImageTests
{
    private static readonly Color Node = Color.FromArgb(0xE0, 0x8A, 0x1E);

    [Fact]
    public void The_built_in_icon_has_every_size_drawn()
    {
        using var stream = TrayIconImage.Open();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0))); // reserved
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2))); // an icon
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4));
        var sizes = Enumerable.Range(0, count).Select(i => bytes[6 + (16 * i)] is 0 ? 256 : bytes[6 + (16 * i)]).ToList();
        Assert.Equal([16, 20, 24, 32, 40, 48, 64, 256], sizes);
        // 256 px is PNG, the rest 32-bit DIBs.
        var last = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(6 + (16 * (count - 1)) + 12));
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, bytes[last..(last + 4)]);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(32)]
    public void The_tray_sizes_load_with_the_node_at_the_centre(int size)
    {
        using var icon = TrayIconImage.Load(new Size(size, size));
        Assert.Equal(size, icon.Width);
        using var image = icon.ToBitmap();
        AssertNode(image.GetPixel(size / 2, size / 2));
        AssertNode(image.GetPixel((size / 2) - 1, (size / 2) - 1));
        Assert.Equal(0, image.GetPixel(0, 0).A); // the tile's rounded corner
    }

    [Fact]
    public void The_bridge_executable_has_the_icon()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "SwAgent.Bridge.exe");
        Assert.True(File.Exists(exe), exe + " is not next to the tests");
        using var icon = Icon.ExtractAssociatedIcon(exe)!;
        using var image = icon.ToBitmap();
        AssertNode(image.GetPixel(image.Width / 2, image.Height / 2));
    }

    /// <summary>Asserts a pixel is the icon's amber node (not anything the stock application icon has at its centre).</summary>
    /// <param name="pixel">The pixel.</param>
    internal static void AssertNode(Color pixel)
    {
        Assert.True(pixel.A == 255 && Math.Abs(pixel.R - Node.R) <= 8 && Math.Abs(pixel.G - Node.G) <= 8 && Math.Abs(pixel.B - Node.B) <= 8,
            $"expected the amber node #E08A1E, got {pixel}");
    }
}
