using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;

// The tray icon is a number, so 16 px uses its own pixel font: scaled text is unreadable at that size.
internal static class TrayIcon
{
    internal static Icon Create(int? percent, bool online, int threshold)
    {
        Color background = !online ? Color.FromArgb(92, 104, 110)
            : percent <= 10 ? Color.FromArgb(220, 48, 48)
            : percent <= threshold ? Color.FromArgb(214, 104, 24)
            : Color.FromArgb(22, 138, 82);
        using (var large = new Bitmap(32, 32))
        using (var small = new Bitmap(16, 16))
        using (var fill = new SolidBrush(background))
        {
            using (Graphics g = Graphics.FromImage(large))
            using (GraphicsPath path = RoundRect(new Rectangle(0, 0, 31, 31), 7))
            using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.FillPath(fill, path);
                string label = percent.HasValue ? percent.Value.ToString() : "—";
                using (var font = new Font("Segoe UI", label.Length >= 3 ? 16f : 22f, FontStyle.Bold, GraphicsUnit.Pixel))
                    g.DrawString(label, font, Brushes.White, new RectangleF(-4, 0, 40, 33), format);
            }
            using (Graphics g = Graphics.FromImage(small))
            {
                g.FillRectangle(fill, 1, 0, 14, 16);
                g.FillRectangle(fill, 0, 1, 16, 14);
                DrawPixelText(g, percent.HasValue ? percent.Value.ToString() : "-", Color.White);
            }
            return CreateMultiSizeIcon(small, large);
        }
    }

    // Glyphs are 3 x 5 cells. Two digits use 2 x 2 px cells; "100" squeezes in with narrow ones.
    private static void DrawPixelText(Graphics g, string text, Color color)
    {
        using (var brush = new SolidBrush(color))
        {
            if (text == "100")
            {
                g.FillRectangle(brush, 1, 3, 2, 10);
                DrawPixelGlyph(g, (char)48, 4, new[] { 2, 1, 2 }, brush);
                DrawPixelGlyph(g, (char)48, 10, new[] { 2, 1, 2 }, brush);
                return;
            }
            int x = (16 - (text.Length * 7 - 1)) / 2;
            foreach (char c in text)
            {
                DrawPixelGlyph(g, c, x, new[] { 2, 2, 2 }, brush);
                x += 7;
            }
        }
    }

    private static void DrawPixelGlyph(Graphics g, char ch, int x, int[] widths, Brush brush)
    {
        byte[] rows = PixelGlyph(ch);
        for (int col = 0; col < 3; x += widths[col++])
            for (int row = 0; row < rows.Length; row++)
                if ((rows[row] & (4 >> col)) != 0) g.FillRectangle(brush, x, 3 + row * 2, widths[col], 2);
    }

    private static byte[] PixelGlyph(char ch)
    {
        if (ch == '0') return new byte[] { 7, 5, 5, 5, 7 };
        if (ch == '1') return new byte[] { 2, 6, 2, 2, 7 };
        if (ch == '2') return new byte[] { 7, 1, 7, 4, 7 };
        if (ch == '3') return new byte[] { 7, 1, 7, 1, 7 };
        if (ch == '4') return new byte[] { 5, 5, 7, 1, 1 };
        if (ch == '5') return new byte[] { 7, 4, 7, 1, 7 };
        if (ch == '6') return new byte[] { 7, 4, 7, 5, 7 };
        if (ch == '7') return new byte[] { 7, 1, 1, 1, 1 };
        if (ch == '8') return new byte[] { 7, 5, 7, 5, 7 };
        if (ch == '9') return new byte[] { 7, 5, 7, 1, 7 };
        return new byte[] { 0, 0, 7, 0, 0 };
    }

    private static Icon CreateMultiSizeIcon(Bitmap small, Bitmap large)
    {
        byte[] smallBytes = BitmapToIconBytes(small);
        byte[] largeBytes = BitmapToIconBytes(large);
        using (MemoryStream stream = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(stream))
        {
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)2);
            int offset = 6 + 32;
            WriteIconDirEntry(writer, 16, smallBytes.Length, offset);
            offset += smallBytes.Length;
            WriteIconDirEntry(writer, 32, largeBytes.Length, offset);
            writer.Write(smallBytes);
            writer.Write(largeBytes);
            writer.Flush();
            stream.Position = 0;
            using (Icon icon = new Icon(stream))
            {
                return (Icon)icon.Clone();
            }
        }
    }

    private static void WriteIconDirEntry(BinaryWriter writer, int size, int dataLength, int offset)
    {
        writer.Write((byte)size);
        writer.Write((byte)size);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write(dataLength);
        writer.Write(offset);
    }

    private static byte[] BitmapToIconBytes(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        int xorStride = w * 4;
        int andStride = ((w + 31) / 32) * 4;
        byte[] xor = new byte[xorStride * h];
        byte[] and = new byte[andStride * h];
        for (int y = 0; y < h; y++)
        {
            int srcY = h - 1 - y;
            for (int x = 0; x < w; x++)
            {
                Color c = bmp.GetPixel(x, srcY);
                int i = y * xorStride + x * 4;
                xor[i] = c.B;
                xor[i + 1] = c.G;
                xor[i + 2] = c.R;
                xor[i + 3] = c.A;
            }
        }

        using (MemoryStream stream = new MemoryStream())
        using (BinaryWriter writer = new BinaryWriter(stream))
        {
            writer.Write(40);
            writer.Write(w);
            writer.Write(h * 2);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write(0);
            writer.Write(xor.Length + and.Length);
            writer.Write(0);
            writer.Write(0);
            writer.Write(0);
            writer.Write(0);
            writer.Write(xor);
            writer.Write(and);
            writer.Flush();
            return stream.ToArray();
        }
    }

    private static GraphicsPath RoundRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        GraphicsPath path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
