using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace DisplayLabs;

/// <summary>
/// A picture as BGRA bytes in a managed array, so the garbage collector sees how big it is (8K images come and go
/// while you edit). GDI+ draws on the same memory for the resampling; the rest are plain loops.
/// <see cref="Alpha"/>: the picture has transparency; otherwise the fourth byte is ignored.
/// </summary>
public sealed class Pix(int w, int h, bool alpha, byte[]? data = null)
{
    public readonly int W = w, H = h;
    public readonly bool Alpha = alpha;
    public readonly byte[] Data = data ?? new byte[w * h * 4];

    /// <summary>Pillow's limit for a decompression bomb: no wallpaper needs more pixels, and it keeps a bad file from eating the memory.</summary>
    const long MaxPixels = 178_956_970;

    public static Pix Solid(int w, int h, byte r, byte g, byte b)
    {
        var p = new Pix(w, h, false);
        for (int i = 0; i < p.Data.Length; i += 4) { p.Data[i] = b; p.Data[i + 1] = g; p.Data[i + 2] = r; p.Data[i + 3] = 255; }
        return p;
    }

    public Pix Clone() => new(W, H, Alpha, (byte[])Data.Clone());

    /// <summary>Same pixels without the transparency (as Pillow's convert('RGB'): alpha is dropped, not blended).</summary>
    public Pix Opaque()
    {
        if (!Alpha) return this;
        var o = new Pix(W, H, false, (byte[])Data.Clone());
        for (int i = 3; i < o.Data.Length; i += 4) o.Data[i] = 255;
        return o;
    }

    // ===== Files =====

    /// <summary>Any picture Windows can read (PNG, JPEG, BMP, WebP, TIFF…). Throws when it can't (see <see cref="Unreadable"/>).</summary>
    public static Pix Load(string path)
    {
        using var stream = File.OpenRead(path);
        return Decode(stream);
    }

    public static Pix Decode(Stream stream)
    {
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        CheckSize(frame.PixelWidth, frame.PixelHeight);
        var f = frame.Format;
        bool alpha = f == PixelFormats.Bgra32 || f == PixelFormats.Pbgra32 || f == PixelFormats.Rgba64 || f == PixelFormats.Prgba64
                     || f == PixelFormats.Rgba128Float || f == PixelFormats.Prgba128Float
                     || (frame.Palette?.Colors.Any(c => c.A < 255) ?? false);
        var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var p = new Pix(bgra.PixelWidth, bgra.PixelHeight, alpha);
        bgra.CopyPixels(p.Data, p.W * 4, 0);
        return p;
    }

    /// <summary>Width and height from the file's header only (fast, for the image list).</summary>
    public static (int W, int H) Measure(string path)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }

    public static void CheckSize(int w, int h)
    {
        if (w <= 0 || h <= 0 || (long)w * h > MaxPixels) throw new InvalidDataException($"{w} × {h} is not a picture this can use");
    }

    /// <summary>The exceptions a missing, damaged or unsupported picture throws (as opposed to a bug).</summary>
    public static bool Unreadable(Exception e) =>
        e is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException
            or COMException or OverflowException or InvalidDataException or InvalidOperationException;

    public BitmapSource ToBitmapSource()
    {
        var b = BitmapSource.Create(W, H, 96, 96, Alpha ? PixelFormats.Bgra32 : PixelFormats.Bgr32, null, Data, W * 4);
        b.Freeze();
        return b;
    }

    /// <summary>PNG, or JPEG at quality 95 (the drift's frames, which come every few minutes).</summary>
    public void Save(string path, bool jpeg = false)
    {
        BitmapEncoder enc = jpeg ? new JpegBitmapEncoder { QualityLevel = 95 } : new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(ToBitmapSource()));
        string tmp = path + ".tmp";
        using (var f = File.Create(tmp)) enc.Save(f);
        File.Move(tmp, path, overwrite: true);
    }

    // ===== Drawing through GDI+ (resampling, rotation, text) =====

    /// <summary>GDI+'s view of a Pix's memory; dispose it before the array is used again.</summary>
    public sealed class Gdi : IDisposable
    {
        GCHandle pin;
        public readonly Bitmap Bitmap;

        public Gdi(Pix p)
        {
            pin = GCHandle.Alloc(p.Data, GCHandleType.Pinned);
            Bitmap = new Bitmap(p.W, p.H, p.W * 4, p.Alpha ? PixelFormat.Format32bppArgb : PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject());
        }

        public void Dispose()
        {
            Bitmap.Dispose();
            pin.Free();
        }
    }

    /// <summary>Resamples the <paramref name="from"/> box of <paramref name="src"/> (sub-pixel, in its pixels) into <paramref name="to"/>, replacing what was there.</summary>
    public static void Draw(Pix dst, Pix src, Rectangle to, RectangleF from, InterpolationMode mode)
    {
        using var d = new Gdi(dst);
        using var s = new Gdi(src);
        using var g = Graphics.FromImage(d.Bitmap);
        g.InterpolationMode = mode;
        g.PixelOffsetMode = PixelOffsetMode.Half;   // box coordinates are pixel edges, as in Pillow
        g.CompositingMode = CompositingMode.SourceCopy;
        using var edges = new ImageAttributes();
        edges.SetWrapMode(WrapMode.TileFlipXY);   // no half-transparent fringe at the box's edges
        g.DrawImage(s.Bitmap, to, from.X, from.Y, from.Width, from.Height, GraphicsUnit.Pixel, edges);
    }

    public Pix Resized(int w, int h, InterpolationMode mode)
    {
        var o = new Pix(w, h, Alpha);
        Draw(o, this, new Rectangle(0, 0, w, h), new RectangleF(0, 0, W, H), mode);
        return o;
    }

    /// <summary>Fits inside max × max keeping the shape; never enlarges (Pillow's thumbnail).</summary>
    public Pix Thumbnail(int max)
    {
        if (W <= max && H <= max) return Clone();
        double k = Math.Min((double)max / W, (double)max / H);
        return Resized(Math.Max((int)Math.Round(W * k), 1), Math.Max((int)Math.Round(H * k), 1), InterpolationMode.HighQualityBicubic);
    }

    /// <summary>Flips and quarter turns, exactly (no resampling).</summary>
    public Pix RotateFlip(RotateFlipType how)
    {
        using var s = new Gdi(this);
        using var copy = (Bitmap)s.Bitmap.Clone();   // RotateFlip works in place: not on our pinned memory
        copy.RotateFlip(how);
        return FromBitmap(copy, Alpha);
    }

    /// <summary>Turned clockwise by <paramref name="degrees"/> around the centre, grown to hold the corners, which are transparent.</summary>
    public Pix Rotated(double degrees, bool fast)
    {
        var (w, h) = Art.RotatedSize(W, H, degrees);
        var o = new Pix(w, h, true);
        using var d = new Gdi(o);
        using var s = new Gdi(this);
        using var g = Graphics.FromImage(d.Bitmap);
        g.InterpolationMode = fast ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TranslateTransform(w / 2f, h / 2f);
        g.RotateTransform((float)degrees);
        g.TranslateTransform(-W / 2f, -H / 2f);
        g.DrawImage(s.Bitmap, 0, 0, W, H);
        return o;
    }

    static Pix FromBitmap(Bitmap b, bool alpha)
    {
        var o = new Pix(b.Width, b.Height, alpha);
        var bits = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < o.H; y++) Marshal.Copy(bits.Scan0 + y * bits.Stride, o.Data, y * o.W * 4, o.W * 4);
        }
        finally { b.UnlockBits(bits); }
        return o;
    }

    // ===== Plain pixel work =====

    /// <summary>The pixels inside x0..x1, y0..y1 (Pillow's crop: beyond the edges is transparent black).</summary>
    public Pix Crop(int x0, int y0, int x1, int y1)
    {
        var o = new Pix(Math.Max(x1 - x0, 1), Math.Max(y1 - y0, 1), Alpha);
        int sx = Math.Max(x0, 0), ex = Math.Min(x1, W);
        if (ex <= sx) return o;
        for (int y = Math.Max(y0, 0); y < Math.Min(y1, H); y++)
            Buffer.BlockCopy(Data, (y * W + sx) * 4, o.Data, ((y - y0) * o.W + sx - x0) * 4, (ex - sx) * 4);
        return o;
    }

    /// <summary>Copies <paramref name="src"/> in at x, y (clipped). Into a picture with transparency, an opaque one lands opaque.</summary>
    public void Paste(Pix src, int x, int y)
    {
        int x0 = Math.Max(x, 0), x1 = Math.Min(x + src.W, W);
        if (x1 <= x0) return;
        for (int yy = Math.Max(y, 0); yy < Math.Min(y + src.H, H); yy++)
        {
            int d = (yy * W + x0) * 4;
            Buffer.BlockCopy(src.Data, ((yy - y) * src.W + x0 - x) * 4, Data, d, (x1 - x0) * 4);
            if (Alpha && !src.Alpha) for (int i = d + 3; i < d + (x1 - x0) * 4; i += 4) Data[i] = 255;
        }
    }

    /// <summary>
    /// Lays <paramref name="src"/> over this at x, y, by its transparency (clipped). The alpha channel here counts as
    /// coverage: it ends up as how much of each pixel has an image in it (the editor's mask).
    /// </summary>
    public void Over(Pix src, int x, int y)
    {
        if (!src.Alpha) { Paste(src, x, y); return; }
        for (int yy = Math.Max(y, 0); yy < Math.Min(y + src.H, H); yy++)
            for (int xx = Math.Max(x, 0); xx < Math.Min(x + src.W, W); xx++)
            {
                int s = ((yy - y) * src.W + xx - x) * 4, d = (yy * W + xx) * 4;
                int a = src.Data[s + 3];
                if (a == 0) continue;
                for (int c = 0; c < 3; c++) Data[d + c] = (byte)((src.Data[s + c] * a + Data[d + c] * (255 - a) + 127) / 255);
                if (Alpha) Data[d + 3] = (byte)((255 * a + Data[d + 3] * (255 - a) + 127) / 255);
            }
    }

    /// <summary>Luma of every pixel (ITU-R 601, as Pillow's convert('L')).</summary>
    public byte[] Grey()
    {
        var o = new byte[W * H];
        for (int i = 0, p = 0; i < o.Length; i++, p += 4)
            o[i] = (byte)((Data[p + 2] * 19595 + Data[p + 1] * 38470 + Data[p] * 7471 + 0x8000) >> 16);
        return o;
    }

    /// <summary>A soft blur (three box passes, close to a Gaussian of radius 4 on these small pictures).</summary>
    public void Blur(int radius = 2)
    {
        var tmp = new byte[Data.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxPass(Data, tmp, W, H, radius, horizontal: true);
            BoxPass(tmp, Data, W, H, radius, horizontal: false);
        }
    }

    static void BoxPass(byte[] src, byte[] dst, int w, int h, int r, bool horizontal)
    {
        int n = horizontal ? w : h, lines = horizontal ? h : w;
        for (int line = 0; line < lines; line++)
            for (int i = 0; i < n; i++)
            {
                int b = 0, g = 0, red = 0;
                for (int k = -r; k <= r; k++)
                {
                    int j = Math.Clamp(i + k, 0, n - 1);
                    int p = (horizontal ? line * w + j : j * w + line) * 4;
                    b += src[p]; g += src[p + 1]; red += src[p + 2];
                }
                int q = (horizontal ? line * w + i : i * w + line) * 4;
                int span = 2 * r + 1;
                dst[q] = (byte)(b / span); dst[q + 1] = (byte)(g / span); dst[q + 2] = (byte)(red / span); dst[q + 3] = 255;
            }
    }

    /// <summary>
    /// Brightness, contrast and saturation, each -100..100 (0 = unchanged), in that order and with Pillow's
    /// ImageEnhance arithmetic; transparency untouched. Returns this same picture when there is nothing to do.
    /// </summary>
    public Pix Adjusted(IReadOnlyDictionary<string, double>? adj)
    {
        if (adj is null || adj.Values.All(v => v == 0)) return this;
        var o = Clone();
        var d = o.Data;
        static byte Clip(double v) => (byte)Math.Clamp((int)v, 0, 255);   // (int) truncates toward zero, as Pillow's blend
        if (adj.GetValueOrDefault("brightness") is var b and not 0)
        {
            double f = 1 + b / 100;
            for (int i = 0; i < d.Length; i += 4) { d[i] = Clip(f * d[i]); d[i + 1] = Clip(f * d[i + 1]); d[i + 2] = Clip(f * d[i + 2]); }
        }
        if (adj.GetValueOrDefault("contrast") is var c and not 0)
        {
            double f = 1 + c / 100;
            int mean = (int)(o.Grey().Average(v => (double)v) + 0.5);
            for (int i = 0; i < d.Length; i += 4)
                for (int k = 0; k < 3; k++) d[i + k] = Clip(mean + f * (d[i + k] - mean));
        }
        if (adj.GetValueOrDefault("saturation") is var s and not 0)
        {
            double f = 1 + s / 100;
            var grey = o.Grey();
            for (int i = 0, p = 0; p < d.Length; i++, p += 4)
                for (int k = 0; k < 3; k++) d[p + k] = Clip(grey[i] + f * (d[p + k] - grey[i]));
        }
        return o;
    }

    public (byte R, byte G, byte B, byte A) this[int x, int y]
    {
        get { int p = (y * W + x) * 4; return (Data[p + 2], Data[p + 1], Data[p], Alpha ? Data[p + 3] : (byte)255); }
        set { int p = (y * W + x) * 4; Data[p] = value.B; Data[p + 1] = value.G; Data[p + 2] = value.R; Data[p + 3] = value.A; }
    }
}
