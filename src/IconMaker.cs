using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// 用 GitHub 官方 Octocat 标志（GitHub-Mark.png）合成 Windows 图标
// 用法: IconMaker.exe <mark.png> <out.ico>
public static class IconMaker
{
    public static void Main(string[] args)
    {
        if (args.Length < 2) { Console.WriteLine("usage: IconMaker <mark.png> <out.ico>"); return; }
        string src = args[0], dst = args[1];

        Bitmap mark = new Bitmap(src);
        int N = 1024;
        Bitmap master = new Bitmap(N, N, PixelFormat.Format32bppArgb);

        // 1) 底板：圆角方形深色 + 细描边
        using (Graphics g = Graphics.FromImage(master))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            Rectangle r = new Rectangle(24, 24, N - 48, N - 48);
            int rad = 200;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(r.X, r.Y, rad, rad, 180, 90);
            path.AddArc(r.Right - rad, r.Y, rad, rad, 270, 90);
            path.AddArc(r.Right - rad, r.Bottom - rad, rad, rad, 0, 90);
            path.AddArc(r.X, r.Bottom - rad, rad, rad, 90, 90);
            path.CloseFigure();
            using (SolidBrush b = new SolidBrush(Color.FromArgb(255, 13, 17, 23))) g.FillPath(b, path);
            using (Pen p = new Pen(Color.FromArgb(255, 48, 54, 61), 5f)) g.DrawPath(p, path);
        }

        // 2) 把官方标志的深色像素当成蒙版，涂成白色画到底板上
        int size = 620;
        int off = (N - size) / 2;
        Bitmap cat = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(cat))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(mark, 0, 0, size, size);
        }

        Bitmap mask = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                Color c = cat.GetPixel(x, y);
                int lum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                int a = 255 - lum;           // 越黑越不透明
                mask.SetPixel(x, y, Color.FromArgb(a, 255, 255, 255));
            }
        }

        using (Graphics g = Graphics.FromImage(master))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawImage(mask, off, off, size, size);
        }

        // 3) 打包多尺寸 ico
        int[] sizes = new int[] { 16, 24, 32, 48, 64, 128, 256 };
        byte[][] data = new byte[sizes.Length][];
        for (int i = 0; i < sizes.Length; i++)
        {
            int s = sizes[i];
            Bitmap bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(master, 0, 0, s, s);
            }
            data[i] = (s >= 256) ? Png(bmp) : Dib(bmp);
            bmp.Dispose();
        }

        using (FileStream fs = File.Create(dst))
        {
            fs.Write(new byte[] { 0, 0, 1, 0 }, 0, 4);          // ICONDIR
            fs.Write(BitConverter.GetBytes((ushort)sizes.Length), 0, 2);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                int s = sizes[i];
                fs.Write(new byte[] { (byte)(s >= 256 ? 0 : s), (byte)(s >= 256 ? 0 : s), 0, 0 }, 0, 4);
                fs.Write(BitConverter.GetBytes((ushort)1), 0, 2);       // planes
                fs.Write(BitConverter.GetBytes((ushort)32), 0, 2);      // bpp
                fs.Write(BitConverter.GetBytes(data[i].Length), 0, 4);
                fs.Write(BitConverter.GetBytes(offset), 0, 4);
                offset += data[i].Length;
            }
            for (int i = 0; i < sizes.Length; i++) fs.Write(data[i], 0, data[i].Length);
        }

        mark.Dispose(); master.Dispose(); mask.Dispose(); cat.Dispose();
        Console.WriteLine("written: " + dst + "  sizes=" + string.Join(",", Array.ConvertAll(sizes, v => v.ToString())));
    }

    static byte[] Png(Bitmap bmp)
    {
        using (MemoryStream ms = new MemoryStream()) { bmp.Save(ms, ImageFormat.Png); return ms.ToArray(); }
    }

    // 32bpp 的 DIB：信息头高度写两倍，随后 BGRA 自下而上，末尾补 AND 掩码
    static byte[] Dib(Bitmap bmp)
    {
        int s = bmp.Width;
        int row = s * 4;
        int maskRow = ((s + 31) / 32) * 4;
        int total = 40 + row * s + maskRow * s;
        byte[] buf = new byte[total];
        BitConverter.GetBytes(40).CopyTo(buf, 0);
        BitConverter.GetBytes(s).CopyTo(buf, 4);
        BitConverter.GetBytes(s * 2).CopyTo(buf, 8);
        BitConverter.GetBytes((ushort)1).CopyTo(buf, 12);
        BitConverter.GetBytes((ushort)32).CopyTo(buf, 14);
        BitConverter.GetBytes(row * s).CopyTo(buf, 20);
        int pos = 40;
        for (int y = s - 1; y >= 0; y--)
        {
            for (int x = 0; x < s; x++)
            {
                Color c = bmp.GetPixel(x, y);
                buf[pos++] = c.B; buf[pos++] = c.G; buf[pos++] = c.R; buf[pos++] = c.A;
            }
        }
        return buf;
    }
}
