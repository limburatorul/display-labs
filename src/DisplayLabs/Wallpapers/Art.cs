using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace DisplayLabs;

/// <summary>A monitor: its stable id (the device interface path Windows' wallpaper API uses), pixels on the desktop, and where it physically sits, in mm.</summary>
public sealed class Mon
{
    public string Id = "", Name = "";
    public int[] Px = new int[4];      // x, y, width, height in desktop pixels
    public double[] Mm = new double[4]; // x, y, width, height in millimetres on the desk

    public Mon Copy() => new() { Id = Id, Name = Name, Px = (int[])Px.Clone(), Mm = (double[])Mm.Clone() };
}

/// <summary>
/// One image of a wallpaper: the original file, then flip / quarter turns (Rot, Flip), then an optional crop (the pieces of
/// a split image): that is <see cref="Base"/>. Then a free rotation in degrees, clockwise. <see cref="Place"/> is
/// (x, y, mm per pixel) of the result on the desk.
/// </summary>
public sealed class Layer
{
    public string? Path;
    public Pix Orig = null!;
    public double[] Place = [0, 0, 1];
    public int Rot;
    public bool Flip;
    public int[]? Crop;
    public double Angle;
    public Dictionary<string, double> Adj = [];

    public (int W, int H) Full;   // after flip and turns, before the crop
    public Pix Base = null!, BasePreview = null!;
    public (int W, int H) Size;   // after the free rotation
    public Pix Preview = null!;   // at most 1600 px, rotated
    public double PRatio;         // Size.W / Preview.W
    public bool Rough;            // the preview was turned with the nearest pixel while a slider moved
    internal (double Angle, Pix Img)? Rotated;
    internal double? Rotating;

    /// <summary>Same pixels, its own place (the drift and the blurred backdrop move a copy).</summary>
    public Layer With(double[] place)
    {
        var c = (Layer)MemberwiseClone();
        c.Place = place;
        c.Adj = new(Adj);
        return c;
    }
}

/// <summary>Spanwyse's arithmetic: images and monitors in real millimetres, and the pictures that come out of them.</summary>
public static class Art
{
    // Display Labs' light colours for the editor.
    public static readonly (byte R, byte G, byte B) Paper = (238, 241, 246), PaperMinor = (225, 230, 238), PaperMajor = (201, 209, 222), Panel = (233, 237, 243);
    public static readonly (byte R, byte G, byte B) Pink = (214, 36, 140);

    static double R(double v) => Math.Round(v);   // Python's round: halves go to the even number
    static int Ri(double v) => (int)Math.Round(v);

    // ===== Rectangles: (x, y, w, h) in mm; a view is (origin x, origin y, pixels per mm) =====

    public static double[] Union(IEnumerable<double[]> rects)
    {
        var rs = rects.ToList();
        double x0 = rs.Min(r => r[0]), y0 = rs.Min(r => r[1]);
        return [x0, y0, rs.Max(r => r[0] + r[2]) - x0, rs.Max(r => r[1] + r[3]) - y0];
    }

    public static (double X, double Y, double K) FitView(IEnumerable<double[]> rects, double w, double h, double margin = 1.15)
    {
        var u = Union(rects);
        double k = Math.Min(w / (u[2] * margin), h / (u[3] * margin));
        return (u[0] + u[2] / 2 - w / 2 / k, u[1] + u[3] / 2 - h / 2 / k, k);
    }

    public static int[] Box(double[] r, (double X, double Y, double K) v) =>
        [Ri((r[0] - v.X) * v.K), Ri((r[1] - v.Y) * v.K), Ri((r[0] + r[2] - v.X) * v.K), Ri((r[1] + r[3] - v.Y) * v.K)];

    public static bool Overlaps(double[] a, double[] b) => a[0] < b[0] + b[2] && b[0] < a[0] + a[2] && a[1] < b[1] + b[3] && b[1] < a[1] + a[3];

    /// <summary>The monitor's pixels per mm.</summary>
    public static double Density(Mon m) => m.Px[2] / m.Mm[2];

    // ===== Layers =====

    /// <summary>The size a rotation by <paramref name="deg"/> grows a w × h picture to (Pillow's rotate(expand=True) arithmetic).</summary>
    public static (int W, int H) RotatedSize(int w, int h, double deg)
    {
        double a = -(((-deg % 360.0) + 360.0) % 360.0) * Math.PI / 180;
        double[] m = [Math.Round(Math.Cos(a), 15), Math.Round(Math.Sin(a), 15), 0, Math.Round(-Math.Sin(a), 15), Math.Round(Math.Cos(a), 15), 0];
        (double, double) Tf(double x, double y) => (m[0] * x + m[1] * y + m[2], m[3] * x + m[4] * y + m[5]);
        (m[2], m[5]) = Tf(-w / 2.0, -h / 2.0);
        m[2] += w / 2.0;
        m[5] += h / 2.0;
        var pts = new[] { Tf(0, 0), Tf(w, 0), Tf(w, h), Tf(0, h) };
        return ((int)(Math.Ceiling(pts.Max(p => p.Item1)) - Math.Floor(pts.Min(p => p.Item1))),
                (int)(Math.Ceiling(pts.Max(p => p.Item2)) - Math.Floor(pts.Min(p => p.Item2))));
    }

    /// <summary>
    /// The layer's pixels for flip / turns and crop (rebuilt only when those change), then the free rotation (null keeps
    /// the current angle).
    /// </summary>
    public static void SetXf(Layer L, int rot, bool flip, int[]? crop, double? angle = null)
    {
        if (L.Base is null || L.Rot != rot || L.Flip != flip || !SameCrop(L.Crop, crop))
        {
            var img = flip ? L.Orig.RotateFlip(RotateFlipType.RotateNoneFlipX) : L.Orig;
            img = rot switch
            {
                1 => img.RotateFlip(RotateFlipType.Rotate90FlipNone),
                2 => img.RotateFlip(RotateFlipType.Rotate180FlipNone),
                3 => img.RotateFlip(RotateFlipType.Rotate270FlipNone),
                _ => img,
            };
            L.Rot = rot;
            L.Flip = flip;
            L.Crop = crop is null ? null : (int[])crop.Clone();
            L.Full = (img.W, img.H);
            L.Base = crop is null ? img : img.Crop(crop[0], crop[1], crop[2], crop[3]);
            L.BasePreview = L.Base.Thumbnail(1600);
        }
        SetRotation(L, angle ?? L.Angle);
    }

    static bool SameCrop(int[]? a, int[]? b) => a is null ? b is null : b is not null && a.SequenceEqual(b);

    /// <summary>
    /// Only the 1600 px preview turns here; <see cref="Source"/> turns the full picture when it is drawn at full size (an
    /// 8K rotation takes seconds). <paramref name="fast"/>, while a slider moves, turns it with the nearest pixel.
    /// </summary>
    public static void SetRotation(Layer L, double angle, bool fast = false)
    {
        L.Angle = angle;
        L.Rotated = null;
        L.Rotating = null;
        L.Size = angle != 0 ? RotatedSize(L.Base.W, L.Base.H, angle) : (L.Base.W, L.Base.H);
        L.Rough = angle != 0 && fast;
        L.Preview = angle != 0 ? L.BasePreview.Rotated(angle, fast) : L.BasePreview;
        L.PRatio = (double)L.Size.W / L.Preview.W;
    }

    /// <summary>The layer's full-resolution pixels, rotated on first use and kept until the angle changes.</summary>
    public static Pix Source(Layer L)
    {
        if (L.Angle == 0) return L.Base;
        if (L.Rotated is not { } r || r.Angle != L.Angle) L.Rotated = r = (L.Angle, L.Base.Rotated(L.Angle, fast: false));
        return r.Img;
    }

    /// <summary>For the editor: the full-resolution pixels if they're ready, else null while a thread turns them.</summary>
    public static Pix? SourceSoon(Layer L)
    {
        if (L.Angle == 0) return L.Base;
        double angle = L.Angle;
        if (L.Rotated is { } r && r.Angle == angle) return r.Img;
        if (L.Rotating != angle)
        {
            L.Rotating = angle;
            var b = L.Base;
            Task.Run(() =>
            {
                var img = b.Rotated(angle, fast: false);
                if (L.Angle == angle && L.Base == b) L.Rotated = (angle, img);   // still wanted
            });
        }
        return null;
    }

    public static Layer LoadLayer(string path, double[]? place = null, int rot = 0, bool flip = false, int[]? crop = null,
                                  IDictionary<string, double>? adj = null, double angle = 0)
    {
        var L = new Layer { Path = path, Place = place is null ? [0, 0, 1] : (double[])place.Clone(), Orig = Opened(path), Adj = adj is null ? [] : new(adj) };
        SetXf(L, rot, flip, crop, angle);
        return L;
    }

    /// <summary>The last few decoded files: an 8K JPEG takes a while to decode, and pairs often reuse one.</summary>
    static readonly List<(string Path, DateTime Changed, Pix Img)> opened = [];

    static Pix Opened(string path)
    {
        var changed = System.IO.File.GetLastWriteTimeUtc(path);
        lock (opened)
        {
            int i = opened.FindIndex(o => o.Path == path && o.Changed == changed);
            if (i >= 0)
            {
                var hit = opened[i];
                opened.RemoveAt(i);
                opened.Add(hit);
                return hit.Img;
            }
        }
        var img = Pix.Load(path);
        lock (opened)
        {
            opened.Add((path, changed, img));
            while (opened.Count > 4) opened.RemoveAt(0);
        }
        return img;
    }

    /// <summary>A quarter turn clockwise ("rot") or a mirror ("flip"), keeping any crop on the same pixels and the centre where it was.</summary>
    public static void Turn(Layer L, string op)
    {
        var (W, H) = L.Full;
        var c = L.Crop;
        int rot;
        bool flip;
        int[]? crop;
        if (op == "rot") { rot = (L.Rot + 1) % 4; flip = L.Flip; crop = c is null ? null : [H - c[3], c[0], H - c[1], c[2]]; }
        else { rot = ((-L.Rot) % 4 + 4) % 4; flip = !L.Flip; crop = c is null ? null : [W - c[2], c[1], W - c[0], c[3]]; }   // mirroring after rotating r == mirroring first, then rotating -r
        var r = LayerRect(L);
        SetXf(L, rot, flip, crop);
        double s = L.Place[2];
        L.Place = [r[0] + r[2] / 2 - L.Size.W * s / 2, r[1] + r[3] / 2 - L.Size.H * s / 2, s];
    }

    /// <summary>Free rotation around the image's centre, keeping its scale.</summary>
    public static void SetAngle(Layer L, double angle, bool fast = false)
    {
        var r = LayerRect(L);
        SetRotation(L, angle, fast);
        double s = L.Place[2];
        L.Place = [r[0] + r[2] / 2 - L.Size.W * s / 2, r[1] + r[3] / 2 - L.Size.H * s / 2, s];
    }

    public static double[] LayerRect(Layer L) => [L.Place[0], L.Place[1], L.Size.W * L.Place[2], L.Size.H * L.Place[2]];

    /// <summary>Scale and centre the image so it covers <paramref name="rect"/> completely.</summary>
    public static void Cover(Layer L, double[] rect)
    {
        double s = Math.Max(rect[2] / L.Size.W, rect[3] / L.Size.H);
        L.Place = [rect[0] + (rect[2] - L.Size.W * s) / 2, rect[1] + (rect[3] - L.Size.H * s) / 2, s];
    }

    /// <summary>
    /// Middle of every seam on axis a: 0 between monitors side by side, 1 between stacked ones. Only neighbours that
    /// overlap on the other axis count, so a third monitor further away adds no cut.
    /// </summary>
    public static HashSet<double> Seams(IList<Mon> mons, int a)
    {
        int b = 1 - a;
        var o = new HashSet<double>();
        foreach (var m in mons)
        {
            var r = m.Mm;
            var beyond = mons.Select(n => n.Mm).Where(q => q[a] >= r[a] + r[a + 2] - 1 && q[b] < r[b] + r[b + 2] && r[b] < q[b] + q[b + 2]).ToList();
            if (beyond.Count > 0) o.Add((r[a] + r[a + 2] + beyond.Min(q => q[a])) / 2);
        }
        return o;
    }

    /// <summary>
    /// Cuts a layer at the seams between monitors (side by side and stacked); each piece keeps its share of the image
    /// and then moves on its own. Tilted images aren't split.
    /// </summary>
    public static List<Layer> Split(Layer L, IList<Mon> mons)
    {
        if (L.Angle != 0) return [L];
        double x = L.Place[0], y = L.Place[1], s = L.Place[2];
        var (w, h) = L.Size;
        var cols = new SortedSet<int> { 0, w };
        foreach (var c in Seams(mons, 0)) if ((c - x) / s is > 0 and var v && v < w) cols.Add(Ri(v));
        var rows = new SortedSet<int> { 0, h };
        foreach (var c in Seams(mons, 1)) if ((c - y) / s is > 0 and var v && v < h) rows.Add(Ri(v));
        if (cols.Count + rows.Count < 5) return [L];
        int ox = L.Crop?[0] ?? 0, oy = L.Crop?[1] ?? 0;
        var pieces = new List<Layer>();
        var cs = cols.ToList();
        var rs = rows.ToList();
        for (int j = 0; j + 1 < rs.Count; j++)
            for (int i = 0; i + 1 < cs.Count; i++)
            {
                var P = new Layer { Path = L.Path, Orig = L.Orig, Place = [x + cs[i] * s, y + rs[j] * s, s], Adj = new(L.Adj) };
                SetXf(P, L.Rot, L.Flip, [ox + cs[i], oy + rs[j], ox + cs[i + 1], oy + rs[j + 1]]);
                pieces.Add(P);
            }
        return pieces;
    }

    /// <summary>
    /// Covers every monitor at the smallest scale (their bounding box), then slides the image along the axis with room to
    /// spare to where the screens show the most detail, so less of what matters falls into bezel gaps. Flat images stay centred.
    /// </summary>
    public static void AutoFit(Layer L, IList<Mon> mons)
    {
        var u = Union(mons.Select(m => m.Mm));
        Cover(L, u);
        double x = L.Place[0], y = L.Place[1], s = L.Place[2];
        double[] spare = [L.Size.W * s - u[2], L.Size.H * s - u[3]];
        int a = spare[0] > 0.5 ? 0 : spare[1] > 0.5 ? 1 : -1;
        if (a < 0 || L.Angle != 0) return;   // same shape as the layout, or tilted (transparent corners aren't detail)

        // Edge energy (Pillow's FIND_EDGES) on the preview, without its border, summed by area for quick boxes.
        var p = L.Preview;
        var grey = p.Grey();
        int ew = p.W - 2, eh = p.H - 2;
        var sum = new long[(ew + 1) * (eh + 1)];
        for (int yy = 0; yy < eh; yy++)
        {
            long row = 0;
            for (int xx = 0; xx < ew; xx++)
            {
                int c = (yy + 1) * p.W + xx + 1, around = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        if (dx != 0 || dy != 0) around += grey[c + dy * p.W + dx];
                row += Math.Clamp(8 * grey[c] - around, 0, 255);
                sum[(yy + 1) * (ew + 1) + xx + 1] = sum[yy * (ew + 1) + xx + 1] + row;
            }
        }
        long Box(int x0, int y0, int x1, int y1)
        {
            x0 = Math.Clamp(x0, 0, ew); x1 = Math.Clamp(x1, 0, ew); y0 = Math.Clamp(y0, 0, eh); y1 = Math.Clamp(y1, 0, eh);
            return sum[y1 * (ew + 1) + x1] - sum[y0 * (ew + 1) + x1] - sum[y1 * (ew + 1) + x0] + sum[y0 * (ew + 1) + x0];
        }
        double k = ew / (L.Size.W * s);   // edge-map pixels per mm
        (long Score, double Centre)? best = null;
        double[] bestAt = [x, y];
        for (int i = 0; i < 41; i++)
        {
            double t = i / 40.0;
            double[] o = [x, y];
            o[a] = u[a] - spare[a] * t;
            long score = 0;
            foreach (var m in mons)
            {
                var r = m.Mm;
                int b0 = Ri((r[0] - o[0]) * k), b1 = Ri((r[1] - o[1]) * k), b2 = Ri((r[0] + r[2] - o[0]) * k), b3 = Ri((r[1] + r[3] - o[1]) * k);
                if (b2 > b0 && b3 > b1) score += Box(b0, b1, b2, b3);
            }
            var key = (score, -Math.Abs(t - 0.5));
            if (best is null || key.CompareTo(best.Value) > 0) { best = key; bestAt = o; }
        }
        L.Place = [bestAt[0], bestAt[1], s];
    }

    /// <summary>How far the most enlarged image on monitor m is stretched there, in screen pixels per image pixel (past about 1.3 it looks soft).</summary>
    public static double Softness(IEnumerable<Layer> layers, Mon m) =>
        layers.Where(L => Overlaps(LayerRect(L), m.Mm)).Select(L => Density(m) * L.Place[2]).DefaultIfEmpty(0).Max();

    /// <summary>(axis, first, second) for every seam; second is the nearest monitor beyond first's edge that faces it.</summary>
    public static List<(int A, Mon First, Mon Second)> SeamPairs(IList<Mon> mons)
    {
        var o = new List<(int, Mon, Mon)>();
        for (int a = 0; a < 2; a++)
        {
            int b = 1 - a;
            foreach (var m in mons)
            {
                var r = m.Mm;
                var beyond = mons.Where(n => n.Mm[a] >= r[a] + r[a + 2] - 1 && n.Mm[b] < r[b] + r[b + 2] && r[b] < n.Mm[b] + n.Mm[b + 2]).ToList();
                if (beyond.Count > 0) o.Add((a, m, beyond.MinBy(n => n.Mm[a])!));
            }
        }
        return o;
    }

    // ===== Drift: a slow pan and zoom =====

    public const int DriftStep = 180, DriftPeriod = 5400;   // s between frames, s per loop
    const double DriftZoom = 0.06;

    /// <summary>
    /// The wallpaper's images slowly zoomed and panned at time t (s) on a loop. Whatever covered a monitor keeps covering
    /// it: a move that would bare an edge is made smaller until it doesn't. Returns copies; the layers aren't touched.
    /// </summary>
    public static List<Layer> Drift(IList<Layer> layers, IList<Mon> mons, double t)
    {
        var u = Union(mons.Select(m => m.Mm));
        double cx = u[0] + u[2] / 2, cy = u[1] + u[3] / 2;
        double phase = 2 * Math.PI * t / DriftPeriod;
        double f = 1 + DriftZoom * (1 - Math.Cos(phase)) / 2;
        (double X, double Y) pan = ((f - 1) * u[2] / 2 * Math.Sin(phase * 2), (f - 1) * u[3] / 2 * Math.Sin(phase * 3));
        var probes = mons.SelectMany(m => Enumerable.Range(0, 81).Select(n => (m.Mm[0] + m.Mm[2] * (n / 9) / 8, m.Mm[1] + m.Mm[3] * (n % 9) / 8))).ToList();
        HashSet<(double, double)> Covered(IEnumerable<Layer> ls) =>
            probes.Where(q => ls.Any(L => Overlaps(LayerRect(L), [q.Item1 - 0.01, q.Item2 - 0.01, 0.02, 0.02]))).ToHashSet();

        var need = Covered(layers);
        foreach (double shrink in new[] { 1, 0.5, 0.25, 0.1, 0 })
        {
            double g = 1 + (f - 1) * shrink, dx = pan.X * shrink, dy = pan.Y * shrink;
            var moved = layers.Select(L => L.With([cx + (L.Place[0] - cx) * g + dx, cy + (L.Place[1] - cy) * g + dy, L.Place[2] * g])).ToList();
            if (need.IsSubsetOf(Covered(moved))) return moved;
        }
        return [.. layers];
    }

    // ===== Rules =====

    /// <summary>The wallpaper whose start time (HH:MM) was most recently passed; before the first one of the day, yesterday's last. -1 if none has a time.</summary>
    public static int PickByTime(IList<Preset> presets, string now)
    {
        var timed = presets.Select((p, i) => (p.Time, i)).Where(t => !string.IsNullOrEmpty(t.Time)).OrderBy(t => t.Time, StringComparer.Ordinal).ThenBy(t => t.i).ToList();
        if (timed.Count == 0) return -1;
        var passed = timed.Where(t => string.CompareOrdinal(t.Time, now) <= 0).ToList();
        return (passed.Count > 0 ? passed : timed)[^1].i;
    }

    /// <summary>The wallpaper whose "show when" rule holds: running apps first (list order), then the virtual desktop on screen, then the Windows theme. -1 if none.</summary>
    public static int ContextMatch(IList<Preset> presets, ISet<string> procs, bool dark, string? desktop = null)
    {
        for (int i = 0; i < presets.Count; i++)
            if (presets[i].When?.App is { Length: > 0 } app && procs.Contains(app.ToLowerInvariant())) return i;
        for (int i = 0; i < presets.Count; i++)
            if (presets[i].When?.Desktop is { Length: > 0 } d && d == desktop) return i;
        for (int i = 0; i < presets.Count; i++)
            if (presets[i].When?.Theme is { Length: > 0 } th && (th == "dark") == dark) return i;
        return -1;
    }

    // ===== Pictures =====

    public enum Quality { Nearest, Bilinear, Best }

    static InterpolationMode Mode(Quality q) => q switch
    {
        Quality.Nearest => InterpolationMode.NearestNeighbor,
        Quality.Bilinear => InterpolationMode.HighQualityBilinear,
        _ => InterpolationMode.HighQualityBicubic,
    };

    /// <summary>
    /// The part of <paramref name="src"/> (placed at ix, iy, s mm per pixel) that falls on <paramref name="rect"/> drawn at
    /// w × h pixels, and where to put it; null if none of it does. Only the visible part is resampled.
    /// </summary>
    public static (Pix Img, int X, int Y)? Render(Pix src, double ix, double iy, double s, double[] rect, int w, int h, Quality q)
    {
        double x = rect[0], y = rect[1], rw = rect[2], rh = rect[3];
        double kx = w / rw, ky = h / rh;   // output pixels per mm
        double c0 = Math.Max((x - ix) / s, 0), c1 = Math.Max((y - iy) / s, 0), c2 = Math.Min((x + rw - ix) / s, src.W), c3 = Math.Min((y + rh - iy) / s, src.H);
        if (c0 >= c2 || c1 >= c3) return null;
        int d0 = Math.Max(Ri((c0 * s + ix - x) * kx), 0), d1 = Math.Max(Ri((c1 * s + iy - y) * ky), 0);
        int d2 = Ri((c2 * s + ix - x) * kx), d3 = Ri((c3 * s + iy - y) * ky);
        int pw = Math.Max(Math.Min(d2, w) - d0, 1), ph = Math.Max(Math.Min(d3, h) - d1, 1);
        var part = new Pix(pw, ph, src.Alpha);
        Pix.Draw(part, src, new Rectangle(0, 0, pw, ph), new RectangleF((float)c0, (float)c1, (float)(c2 - c0), (float)(c3 - c1)), Mode(q));
        return (part, d0, d1);
    }

    /// <summary>All the wallpaper's images (last on top) over the physical <paramref name="rect"/>, on <paramref name="under"/> (default black).</summary>
    public static Pix Paint(IList<Layer> layers, double[] rect, int w, int h, bool preview = false, Pix? under = null, bool fast = false)
    {
        var o = under?.Clone() ?? Pix.Solid(w, h, 0, 0, 0);
        var quick = fast ? Quality.Nearest : Quality.Bilinear;
        foreach (var L in layers)
        {
            double x = L.Place[0], y = L.Place[1], s = L.Place[2];
            var part = preview && w / rect[2] * s * L.PRatio <= 1   // the preview is sharp enough; zoomed in, the source
                ? Render(L.Preview, x, y, s * L.PRatio, rect, w, h, quick)
                : Render(Source(L), x, y, s, rect, w, h, preview ? quick : Quality.Best);
            if (part is var (img, px, py)) o.Over(img.Adjusted(L.Adj), px, py);
        }
        return o;
    }

    /// <summary>
    /// The editor's quick form: the images over <paramref name="rect"/> with their coverage in the alpha channel.
    /// Full-resolution pixels only when zoomed past the preview, never while something moves, and a tilted one only once
    /// its rotation is ready.
    /// </summary>
    public static Pix PaintEditor(IList<Layer> layers, double[] rect, int w, int h, bool fast = false)
    {
        var lay = new Pix(w, h, true);
        var quick = fast ? Quality.Nearest : Quality.Bilinear;
        foreach (var L in layers)
        {
            double x = L.Place[0], y = L.Place[1], s = L.Place[2];
            var src = !fast && w / rect[2] * s * L.PRatio > 1 ? SourceSoon(L) : null;
            var part = src is not null ? Render(src, x, y, s, rect, w, h, quick) : Render(L.Preview, x, y, s * L.PRatio, rect, w, h, quick);
            if (part is var (img, px, py)) lay.Over(img.Adjusted(L.Adj), px, py);
        }
        return lay;
    }

    /// <summary>
    /// What shows on a monitor where no image covers it: a colour (#rrggbb), or "blur": the bottom image blurred to fill it.
    /// <paramref name="rect"/> is the area drawn at w × h; <paramref name="partOf"/> the whole monitor when only part is on screen.
    /// </summary>
    public static Pix Backdrop(IList<Layer> layers, double[] rect, int w, int h, string fill, double[]? partOf = null)
    {
        if (fill == "blur" && layers.Count > 0)
        {
            var L = layers[0].With((double[])layers[0].Place.Clone());
            Cover(L, partOf ?? rect);
            int sw = Math.Max(w / 16, 1), sh = Math.Max(h / 16, 1);
            var small = Pix.Solid(sw, sh, 0, 0, 0);
            if (Render(L.Preview, L.Place[0], L.Place[1], L.Place[2] * L.PRatio, rect, sw, sh, Quality.Bilinear) is var (img, x, y)) small.Over(img, x, y);
            small.Blur();
            return small.Resized(w, h, InterpolationMode.HighQualityBilinear);
        }
        var c = Hex(fill);
        return Pix.Solid(w, h, c.R, c.G, c.B);
    }

    public static (byte R, byte G, byte B) Hex(string color) =>
        color is ['#', _, _, _, _, _, _] && int.TryParse(color[1..], System.Globalization.NumberStyles.HexNumber, null, out int v)
            ? ((byte)(v >> 16), (byte)(v >> 8), (byte)v) : ((byte)0, (byte)0, (byte)0);

    /// <summary>One monitor's wallpaper at its native resolution.</summary>
    public static Pix MonitorImage(IList<Layer> layers, Mon m, string fill)
    {
        int w = m.Px[2], h = m.Px[3];
        return Paint(layers, m.Mm, w, h, under: Backdrop(layers, m.Mm, w, h, fill));
    }

    /// <summary>The whole desktop as one picture, sized to the virtual desktop's bounding box.</summary>
    public static Pix Compose(IList<Layer> layers, IList<Mon> mons, string fill = "#000000")
    {
        var u = Union(mons.Select(m => m.Px.Select(v => (double)v).ToArray()));
        var o = Pix.Solid((int)u[2], (int)u[3], 0, 0, 0);
        foreach (var m in mons) o.Paste(MonitorImage(layers, m, fill), m.Px[0] - (int)u[0], m.Px[1] - (int)u[1]);
        return o;
    }

    static (double, double, double, int, int, double)? paperKey;
    static Pix? paperCache;

    /// <summary>The background grid in real millimetres: every step and every 10 steps, thinned out when zoomed far out. Callers get their own copy.</summary>
    public static Pix GraphPaper((double X, double Y, double K) view, int w, int h, double step = 10)
    {
        var key = (view.X, view.Y, view.K, w, h, step);
        if (paperKey == key && paperCache is not null) return paperCache.Clone();
        var img = Pix.Solid(w, h, Paper.R, Paper.G, Paper.B);
        foreach (var (st, color) in new[] { (step, PaperMinor), (step * 10, PaperMajor) })
        {
            if (st * view.K < 6) continue;
            for (int a = 0; a < 2; a++)
            {
                double o = a == 0 ? view.X : view.Y;
                int size = a == 0 ? w : h;
                for (long n = (long)Math.Floor(o / st); n <= (long)Math.Ceiling((o + size / view.K) / st); n++)
                {
                    int p = Ri((n * st - o) * view.K);
                    if (p < 0 || p >= size) continue;
                    if (a == 0) for (int yy = 0; yy < h; yy++) img[p, yy] = (color.R, color.G, color.B, 255);
                    else for (int xx = 0; xx < w; xx++) img[xx, p] = (color.R, color.G, color.B, 255);
                }
            }
        }
        (paperKey, paperCache) = (key, img);
        return img.Clone();
    }

    /// <summary>The editor's picture: monitors show exactly what they'll display; image parts off the screens are ghosted over the grid.</summary>
    public static Pix PreviewImage(IList<Layer> layers, IList<Mon> mons, (double X, double Y, double K) view, int w, int h,
                                   bool paper = true, double step = 10, string fill = "#000000", bool fast = false)
    {
        var lay = layers.Count > 0 ? PaintEditor(layers, [view.X, view.Y, w / view.K, h / view.K], w, h, fast) : null;
        Pix img;
        if (!paper) img = Pix.Solid(w, h, Panel.R, Panel.G, Panel.B);
        else
        {
            img = GraphPaper(view, w, h, step);
            if (lay is not null)   // the images at 40 % over the grid, where there are images
                for (int i = 0; i < img.Data.Length; i += 4)
                {
                    int m = lay.Data[i + 3];
                    if (m == 0) continue;
                    for (int c = 0; c < 3; c++)
                    {
                        int g = img.Data[i + c], blend = (int)(g + 0.4 * (lay.Data[i + c] - g));
                        img.Data[i + c] = (byte)((blend * m + g * (255 - m) + 127) / 255);
                    }
                }
        }
        foreach (var mon in mons)
        {
            var b = Box(mon.Mm, view);
            // Only the part of the monitor that is on the canvas: zoomed in, a monitor can be 7000 px wide.
            int v0 = Math.Max(b[0], 0), v1 = Math.Max(b[1], 0), v2 = Math.Min(b[2], w), v3 = Math.Min(b[3], h);
            if (v0 >= v2 || v1 >= v3) continue;
            var shown = lay?.Crop(v0, v1, v2, v3);
            if (shown is not null && Covered(shown)) { img.Paste(shown, v0, v1); continue; }   // fully covered: no backdrop needed
            var seen = new[] { view.X + v0 / view.K, view.Y + v1 / view.K, (v2 - v0) / view.K, (v3 - v1) / view.K };
            var screen = Backdrop(layers, seen, v2 - v0, v3 - v1, fill, partOf: mon.Mm);
            if (shown is not null) screen.Over(shown, 0, 0);
            img.Paste(screen, v0, v1);
        }
        return img;
    }

    static bool Covered(Pix p)
    {
        for (int i = 3; i < p.Data.Length; i += 4) if (p.Data[i] != 255) return false;
        return true;
    }

    /// <summary>
    /// What two monitors will show on either side of the seam nearest <paramref name="at"/> (mm): their own pixels, on their
    /// own pixel grid, joined without the bezel gap at one physical scale. A line crossing the seam must meet in here.
    /// Null for a single monitor.
    /// </summary>
    public static (Pix Img, Mon First, Mon Second)? SeamLoupe(IList<Layer> layers, IList<Mon> mons, string fill, (double X, double Y) at,
                                                             int width = 440, int height = 280, double scale = 14)
    {
        (double D, int A, Mon M1, Mon M2, double Along)? best = null;
        double[] pt = [at.X, at.Y];
        foreach (var (a, m1, m2) in SeamPairs(mons))
        {
            int b = 1 - a;
            double[] r1 = m1.Mm, r2 = m2.Mm;
            double lo = Math.Max(r1[b], r2[b]), hi = Math.Min(r1[b] + r1[b + 2], r2[b] + r2[b + 2]);
            double along = Math.Min(Math.Max(pt[b], lo), hi);
            double d = Math.Abs(pt[a] - (r1[a] + r1[a + 2] + r2[a]) / 2) + Math.Abs(pt[b] - along);
            if (best is null || d < best.Value.D) best = (d, a, m1, m2, along);
        }
        if (best is not { } bs) return null;
        int A = bs.A, B = 1 - A;
        int[] size = [width, height];
        double half = size[A] / 2.0 / scale, span = size[B] / scale;   // mm shown on each side of the seam, and along it
        var o = Pix.Solid(width, height, Paper.R, Paper.G, Paper.B);
        foreach (var (m, side) in new[] { (bs.M1, 0), (bs.M2, 1) })
        {
            double[] r = m.Mm;
            double k = Density(m);
            double edge = side == 0 ? r[A] + r[A + 2] : r[A];
            double loA = side == 0 ? Math.Max(edge - half, r[A]) : edge, hiA = side == 0 ? edge : Math.Min(edge + half, r[A] + r[A + 2]);
            double loB = Math.Max(bs.Along - span / 2, r[B]), hiB = Math.Min(bs.Along + span / 2, r[B] + r[B + 2]);
            if (hiB <= loB) continue;
            // whole pixels of this monitor
            loA = r[A] + Math.Floor((loA - r[A]) * k) / k; hiA = r[A] + Math.Ceiling((hiA - r[A]) * k) / k;
            loB = r[B] + Math.Floor((loB - r[B]) * k) / k; hiB = r[B] + Math.Ceiling((hiB - r[B]) * k) / k;
            var rect = new double[4];
            int[] n = new int[2];
            rect[A] = loA; rect[A + 2] = hiA - loA; rect[B] = loB; rect[B + 2] = hiB - loB;
            n[A] = Math.Max(Ri(rect[A + 2] * k), 1); n[B] = Math.Max(Ri(rect[B + 2] * k), 1);
            var pix = Paint(layers, rect, n[0], n[1], under: Backdrop(layers, rect, n[0], n[1], fill, partOf: r));
            var big = pix.Resized(Math.Max(Ri(rect[2] * scale), 1), Math.Max(Ri(rect[3] * scale), 1), InterpolationMode.NearestNeighbor);
            int[] atPx = new int[2];
            atPx[A] = side == 0 ? Ri((loA - (edge - half)) * scale) : Ri(size[A] / 2.0 + (loA - edge) * scale);
            atPx[B] = Ri((loB - (bs.Along - span / 2)) * scale);
            o.Paste(big, atPx[0], atPx[1]);
        }
        int c = size[A] / 2;
        foreach (var (t0, t1) in new[] { (0, 10), (size[B] - 10, size[B]) })   // ticks marking the seam, off the pixels that matter
            for (int t = t0; t < t1; t++)
                for (int d = -1; d <= 0; d++)
                    if (A == 0) o[c + d, t] = (Pink.R, Pink.G, Pink.B, 255);
                    else o[t, c + d] = (Pink.R, Pink.G, Pink.B, 255);
        return (o, bs.M1, bs.M2);
    }

    /// <summary>
    /// A canvas to paint a wallpaper on for this layout: the whole layout at the sharpest monitor's density, each monitor
    /// outlined and labelled. A picture of this size placed back on the layout covers it exactly, monitor for monitor.
    /// </summary>
    public static Pix Template(IList<Mon> mons)
    {
        var u = Union(mons.Select(m => m.Mm));
        double k = mons.Max(Density);
        var o = Pix.Solid(Ri(u[2] * k), Ri(u[3] * k), 48, 48, 48);
        using var gdi = new Pix.Gdi(o);
        using var g = Graphics.FromImage(gdi.Bitmap);
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        using var font = new Font("Segoe UI", Math.Max(Ri(8 * k), 12), GraphicsUnit.Pixel);   // 8 mm tall on the screen
        float line = Math.Max(Ri(k / 2), 2);
        using var outline = new Pen(System.Drawing.Color.FromArgb(25, 227, 255), line) { Alignment = PenAlignment.Inset };
        using var cross = new Pen(System.Drawing.Color.FromArgb(170, 170, 170), line);
        using var paper = new SolidBrush(System.Drawing.Color.FromArgb(226, 226, 226));
        using var ink = new SolidBrush(System.Drawing.Color.FromArgb(70, 70, 70));
        foreach (var m in mons)
        {
            double x = m.Mm[0], y = m.Mm[1], mw = m.Mm[2], mh = m.Mm[3];
            int b0 = Ri((x - u[0]) * k), b1 = Ri((y - u[1]) * k), b2 = Ri((x + mw - u[0]) * k), b3 = Ri((y + mh - u[1]) * k);
            g.FillRectangle(paper, b0, b1, b2 - b0, b3 - b1);
            g.DrawRectangle(outline, b0, b1, b2 - b0 - 1, b3 - b1 - 1);
            int cx = (b0 + b2) / 2, cy = (b1 + b3) / 2;
            g.DrawLine(cross, cx, b1, cx, b3);
            g.DrawLine(cross, b0, cy, b2, cy);
            g.DrawString($"{m.Name}   {m.Px[2]} × {m.Px[3]} px   {mw:0} × {mh:0} mm", font, ink, (float)(b0 + 6 * k), (float)(b1 + 5 * k));
        }
        return o;
    }
}
