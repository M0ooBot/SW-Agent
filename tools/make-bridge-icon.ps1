<#
.SYNOPSIS
  Draws the bridge's icon, src\SwAgent.Bridge\Tray\SwAgent.ico (the tray icon and the executable's icon), from the
  design in src\SwAgent.Bridge\Tray\SwAgent.svg.
.DESCRIPTION
  A light rounded tile with a grey border, a wire-frame part (a hexagon with an inner Y) in dark lines, and an amber
  node at its centre. Drawn at each size Windows asks for (16, 20, 24, 32, 40, 48, 64 and 256 px) rather than scaled
  from one. At 16 and 20 px the geometry is snapped to the pixel grid: the tile's border is one full pixel, the lines
  1.5 px through pixel centres (a whole pixel each, edged by a quarter), the Y's stem, on the centre line, two whole
  pixels, and the node a four-pixel disc in whole pixels, so the hexagon, the node and the tile's edge stay crisp on a light or a dark
  taskbar. At 24 px (the tray at 150 %) the points are snapped to pixel edges and the lines are two whole pixels.
  Every size is mirrored left to right after drawing (the design is symmetric, GDI+'s anti-aliasing not quite).
  Sizes up to 64 px are 32-bit DIB frames, 256 px is PNG, as Windows' own icons are. Run it with Windows PowerShell
  (System.Drawing) after changing the design (here and in the .svg alike); the .ico is committed.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\make-bridge-icon.ps1
#>
param([string]$Out = (Join-Path $PSScriptRoot '..\src\SwAgent.Bridge\Tray\SwAgent.ico'))
$ErrorActionPreference = 'Stop'

# The design, in the .svg's 32-unit square. Colours as #RRGGBB.
$Tile = '#E9EDF1'    # the tile's fill
$Border = '#8A96A3'  # the tile's border, 1/32 wide (one pixel at least)
$Lines = '#1E2730'   # the hexagon and the inner Y, 2.4/32 wide (1.5 px at least), round joins and caps
$Node = '#E08A1E'    # the centre node, radius 3.4/32

Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

public static class SwAgentIcon
{
    // The .svg's geometry, in units of 1/32 of the icon.
    static readonly PointF[] Hexagon = { new PointF(16, 5), new PointF(26, 10.5f), new PointF(26, 21.5f), new PointF(16, 27), new PointF(6, 21.5f), new PointF(6, 10.5f) };
    static readonly PointF[] Spokes = { new PointF(16, 27), new PointF(6, 10.5f), new PointF(26, 10.5f) };
    const float Centre = 16, TileEdge = 1, TileRadius = 7, BorderWidth = 1, LineWidth = 2.4f, NodeRadius = 3.4f;

    public static Bitmap Draw(int size, Color tile, Color border, Color lines, Color node)
    {
        bool snap = size <= 20;          // 1.5 px lines through pixel centres
        bool whole = size == 24;         // 2 px lines between pixel edges (1.8 px drawn exactly would blur)
        float s = size / 32f;
        float c = size / 2f;
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality; // integer coordinates are pixel edges

            // The tile: its outer edge and its border on whole pixels at every size.
            float edge = snap ? 0 : (float)Math.Round(TileEdge * s);
            float bw = Math.Max(1, (float)Math.Round(BorderWidth * s));
            float radius = TileRadius * s;
            var outer = new RectangleF(edge, edge, size - 2 * edge, size - 2 * edge);
            var stroke = RectangleF.Inflate(outer, -bw / 2, -bw / 2);
            using (var path = Rounded(stroke, Math.Max(1, radius - bw / 2)))
            using (var fill = new SolidBrush(tile))
            using (var pen = new Pen(border, bw))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            // The hexagon and the Y. Snapped: points through pixel centres (the centre stays where it is), so a 1.5 px
            // line covers a whole pixel and the drawing stays symmetric; the stem, on the centre line, which falls on a
            // pixel edge, is two whole pixels instead.
            float width = whole ? 2 : Math.Max(1.5f, LineWidth * s);
            Func<PointF, PointF> at = p => snap
                ? new PointF(Snap(p.X * s, c), Snap(p.Y * s, c))
                : whole ? new PointF(Whole(p.X * s, c), Whole(p.Y * s, c)) : new PointF(p.X * s, p.Y * s);
            var centre = at(new PointF(Centre, Centre));
            using (var pen = new Pen(lines, width) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var stem = new Pen(lines, 2) { StartCap = LineCap.Flat, EndCap = LineCap.Round })
            {
                var hexagon = new PointF[Hexagon.Length];
                for (int i = 0; i < Hexagon.Length; i++) hexagon[i] = at(Hexagon[i]);
                g.DrawPolygon(pen, hexagon);
                foreach (var p in Spokes)
                {
                    var end = at(p);
                    g.DrawLine(snap && end.X == centre.X ? stem : pen, centre, end);
                }
            }

            // The node over the joint; snapped, a four-pixel disc drawn in whole pixels (a square without its corners).
            using (var fill = new SolidBrush(node))
            {
                if (snap)
                {
                    g.SmoothingMode = SmoothingMode.None;
                    g.FillRectangle(fill, centre.X - 1, centre.Y - 2, 2, 4);
                    g.FillRectangle(fill, centre.X - 2, centre.Y - 1, 4, 2);
                }
                else
                {
                    float r = NodeRadius * s;
                    g.FillEllipse(fill, centre.X - r, centre.Y - r, 2 * r, 2 * r);
                }
            }
        }
        // The design is symmetric left to right, GDI+'s anti-aliasing not quite: the left half is mirrored onto the
        // right so both sides match pixel for pixel.
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size / 2; x++)
                bmp.SetPixel(size - 1 - x, y, bmp.GetPixel(x, y));
        return bmp;
    }

    // To the nearest pixel centre, measured from the centre of the icon (a pixel edge), which stays put.
    static float Snap(float v, float c)
    {
        float d = Math.Abs(v - c);
        if (d < 0.01f) return c;
        return c + Math.Sign(v - c) * ((float)Math.Round(d - 0.5f) + 0.5f);
    }

    // To the nearest pixel edge, a half rounded towards the centre of the icon.
    static float Whole(float v, float c)
    {
        float d = Math.Abs(v - c);
        return c + Math.Sign(v - c) * (float)Math.Ceiling(d - 0.5f);
    }

    static GraphicsPath Rounded(RectangleF b, float r)
    {
        var p = new GraphicsPath();
        float d = 2 * r;
        p.AddArc(b.X, b.Y, d, d, 180, 90);
        p.AddArc(b.Right - d, b.Y, d, d, 270, 90);
        p.AddArc(b.Right - d, b.Bottom - d, d, d, 0, 90);
        p.AddArc(b.X, b.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // A 32-bit DIB frame: the colour rows bottom-up, then the AND mask (set where fully transparent).
    static byte[] Dib(Bitmap bmp)
    {
        int n = bmp.Width;
        int maskStride = ((n + 31) / 32) * 4;
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            w.Write(40); w.Write(n); w.Write(n * 2); w.Write((short)1); w.Write((short)32);
            w.Write(0); w.Write(n * n * 4 + maskStride * n); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = n - 1; y >= 0; y--)
                for (int x = 0; x < n; x++)
                {
                    var c = bmp.GetPixel(x, y);
                    w.Write(c.B); w.Write(c.G); w.Write(c.R); w.Write(c.A);
                }
            for (int y = n - 1; y >= 0; y--)
            {
                var row = new byte[maskStride];
                for (int x = 0; x < n; x++)
                    if (bmp.GetPixel(x, y).A == 0)
                        row[x / 8] |= (byte)(0x80 >> (x % 8));
                w.Write(row);
            }
            return ms.ToArray();
        }
    }

    public static void Write(string path, int[] sizes, Color tile, Color border, Color lines, Color node)
    {
        var frames = new List<byte[]>();
        foreach (var size in sizes)
            using (var bmp = Draw(size, tile, border, lines, node))
            {
                if (size >= 256)
                    using (var png = new MemoryStream()) { bmp.Save(png, ImageFormat.Png); frames.Add(png.ToArray()); }
                else
                    frames.Add(Dib(bmp));
            }
        using (var f = File.Create(path))
        using (var w = new BinaryWriter(f))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(frames[i].Length); w.Write(offset);
                offset += frames[i].Length;
            }
            foreach (var frame in frames) w.Write(frame);
        }
    }
}
'@
function ConvertTo-Color([string] $Hex) { [System.Drawing.ColorTranslator]::FromHtml($Hex) }
$full = [System.IO.Path]::GetFullPath($Out)
[SwAgentIcon]::Write($full, [int[]](16, 20, 24, 32, 40, 48, 64, 256), (ConvertTo-Color $Tile), (ConvertTo-Color $Border), (ConvertTo-Color $Lines), (ConvertTo-Color $Node))
"wrote $full"
