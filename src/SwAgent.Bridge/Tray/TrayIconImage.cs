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

    /// <summary>Ask's badge: a blue disc in a white ring, 7 of 16 pixels.</summary>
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
        // A one-pixel edge up to the tray at 150 % (24 px), two from 32 px.
        var edge = size >= 32 ? 2 : 1;
        using var graphics = Graphics.FromImage(image);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality; // integer coordinates are pixel edges
        if (mode == SafetyMode.Ask)
        {
            // 7 of 16 px (7 px in the 16 px tray icon): the disc's box ends on the icon's edge and starts on a whole pixel.
            var disc = (int)Math.Round(size * 7 / 16.0, MidpointRounding.AwayFromZero);
            using var ring = new SolidBrush(Color.White);
            using var fill = new SolidBrush(AskBadge);
            graphics.FillEllipse(ring, size - disc, size - disc, disc, disc);
            graphics.FillEllipse(fill, size - disc + edge, size - disc + edge, disc - (2 * edge), disc - (2 * edge));
            return;
        }
        if (mode != SafetyMode.Auto)
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Only Ask and Auto have a badge.");
        // An odd width, so the apex and the exclamation mark sit on a pixel column's centre.
        var box = (size / 2) | 1;
        var left = size - box;
        // A one-pixel light halo up and to the left separates the triangle from the icon's lines at 16 px.
        using (var halo = new SolidBrush(Color.White))
            graphics.FillPolygon(halo, Triangle(left - 1, size + 1, box + 2));
        using (var ink = new SolidBrush(Ink))
            graphics.FillPolygon(ink, Triangle(left, size, box));
        using (var fill = new SolidBrush(AutoBadge))
            graphics.FillPolygon(fill, Triangle(left + edge, size - edge, box - (2 * edge)));
        // The exclamation mark on whole pixels: a stem and, one pixel below it, a dot.
        graphics.SmoothingMode = SmoothingMode.None;
        using var mark = new SolidBrush(Ink);
        var stroke = size >= 32 ? 3 : 1;
        var x = left + ((box - stroke) / 2);
        var top = left + (int)Math.Round(box * 0.36, MidpointRounding.AwayFromZero);
        var dot = size - edge - stroke - 1;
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
