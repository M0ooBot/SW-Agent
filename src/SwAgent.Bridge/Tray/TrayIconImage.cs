using System.Buffers.Binary;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using SwAgent.Core.Safety;

namespace SwAgent.Bridge.Tray;

/// <summary>
/// The bridge's icon, Tray/SwAgent.ico (drawn by tools/make-bridge-icon.ps1 from Tray/SwAgent.svg), embedded for the tray
/// and set as the executable's icon too.
/// </summary>
internal static class TrayIconImage
{
    /// <summary>The embedded resource's name.</summary>
    public const string ResourceName = "SwAgent.Bridge.SwAgent.ico";

    /// <summary>Opens the .ico file as it was built in.</summary>
    /// <returns>The stream; the caller disposes it.</returns>
    public static Stream Open() =>
        typeof(TrayIconImage).Assembly.GetManifestResourceStream(ResourceName)
        ?? throw new InvalidOperationException($"The icon resource {ResourceName} is missing from {typeof(TrayIconImage).Assembly.GetName().Name}.");

    /// <summary>The icon at the size asked for (the frame Windows picks for it).</summary>
    /// <param name="size">The size, the tray's small icon size for the notification area.</param>
    /// <returns>The icon; the caller disposes it.</returns>
    public static Icon Load(Size size)
    {
        using var stream = Open();
        return new Icon(stream, size);
    }

    /// <summary>Ask's badge: a blue disc in a white ring.</summary>
    internal static readonly Color AskBadge = Color.FromArgb(0x0F, 0x6C, 0xBD);

    /// <summary>Auto's badge: a warning-yellow triangle with a dark edge and exclamation mark.</summary>
    internal static readonly Color AutoBadge = Color.FromArgb(0xFF, 0xB9, 0x00);

    /// <summary>The badges' dark ink, the icon's line colour.</summary>
    internal static readonly Color Ink = Color.FromArgb(0x1E, 0x27, 0x30);

    /// <summary>
    /// The icon for a safety mode (SPEC/11 §5.1 item 3): Guarded is the plain icon; Ask adds a blue disc and Auto a yellow
    /// warning triangle in the bottom-right corner, different in shape as well as colour. Drawn at the exact size, its edges
    /// on whole pixels.
    /// </summary>
    /// <param name="size">The size, the tray's small icon size for the notification area.</param>
    /// <param name="mode">The mode.</param>
    /// <returns>The icon; the caller disposes it.</returns>
    public static Icon Load(Size size, SafetyMode mode)
    {
        if (mode == SafetyMode.Guarded)
            return Load(size);
        using var plain = Load(size);
        using var image = plain.ToBitmap();
        DrawBadge(image, mode);
        return FromBitmap(image);
    }

    /// <summary>Draws a mode's badge over the bottom-right corner of an icon image.</summary>
    /// <param name="image">The square icon image.</param>
    /// <param name="mode">Ask or Auto.</param>
    internal static void DrawBadge(Bitmap image, SafetyMode mode)
    {
        var size = image.Width;
        // 9 of 16 px, a 1 px edge up to 20 px and 2 px from 24 px (the tray at 150 %).
        var badge = (int)Math.Round(size * 9 / 16.0, MidpointRounding.AwayFromZero);
        var edge = size >= 24 ? 2 : 1;
        var left = size - badge;
        using var graphics = Graphics.FromImage(image);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality; // integer coordinates are pixel edges
        if (mode == SafetyMode.Ask)
        {
            using var ring = new SolidBrush(Color.White);
            using var fill = new SolidBrush(AskBadge);
            graphics.FillEllipse(ring, left, left, badge, badge);
            graphics.FillEllipse(fill, left + edge, left + edge, badge - (2 * edge), badge - (2 * edge));
            return;
        }
        if (mode != SafetyMode.Auto)
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only Ask and Auto have a badge.");
        using (var ink = new SolidBrush(Ink))
            graphics.FillPolygon(ink, Triangle(left, size, badge));
        using (var fill = new SolidBrush(AutoBadge))
            graphics.FillPolygon(fill, Triangle(left + edge, size - edge, badge - (2 * edge)));
        // The exclamation mark on whole pixels, on the triangle's centre line: a stem and a dot, one or two pixels wide.
        graphics.SmoothingMode = SmoothingMode.None;
        using var mark = new SolidBrush(Ink);
        var stroke = edge;
        var x = left + ((badge - stroke) / 2);
        var top = size - badge + (int)Math.Round(badge * 0.36);
        var dot = size - edge - stroke - (size >= 24 ? 1 : 0);
        graphics.FillRectangle(mark, x, top, stroke, Math.Max(stroke, dot - top - stroke));
        graphics.FillRectangle(mark, x, dot, stroke, stroke);
    }

    // An upward triangle filling a square of the given side whose bottom edge is at the given y.
    private static PointF[] Triangle(float left, float bottom, float side) =>
        [new(left + (side / 2), bottom - side), new(left + side, bottom), new(left, bottom)];

    // A one-frame .ico (32-bit DIB with alpha, as the built-in sizes are) in memory, so the Icon owns its handle.
    private static Icon FromBitmap(Bitmap image)
    {
        var (width, height) = (image.Width, image.Height);
        var maskStride = ((width + 31) / 32) * 4;
        var pixels = width * height * 4;
        var dib = 40 + pixels + (maskStride * height);
        var bytes = new byte[6 + 16 + dib];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt16LittleEndian(span[2..], 1); // an icon
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], 1); // one frame
        span[6] = (byte)(width >= 256 ? 0 : width);
        span[7] = (byte)(height >= 256 ? 0 : height);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], 1); // planes
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], 32); // bits per pixel
        BinaryPrimitives.WriteInt32LittleEndian(span[14..], dib);
        BinaryPrimitives.WriteInt32LittleEndian(span[18..], 22);
        var header = span[22..];
        BinaryPrimitives.WriteInt32LittleEndian(header, 40);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], height * 2); // the colour rows and the mask rows
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], 32);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], pixels + (maskStride * height));
        var data = image.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[width * 4];
            for (var y = 0; y < height; y++)
            {
                // Bottom-up rows of BGRA, the same layout as Format32bppArgb's rows in memory.
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + (y * data.Stride), row, 0, row.Length);
                row.CopyTo(header[(40 + ((height - 1 - y) * width * 4))..]);
            }
        }
        finally
        {
            image.UnlockBits(data);
        }
        // The AND mask stays all zero: the alpha channel decides.
        using var stream = new MemoryStream(bytes);
        return new Icon(stream, width, height);
    }
}
