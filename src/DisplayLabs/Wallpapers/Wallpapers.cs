using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows.Interop;
using System.Windows.Threading;

namespace DisplayLabs;

// ===== What is saved (the same shape Spanwyse wrote, so its file moves over as it is) =====

public sealed class SavedLayer
{
    public string Path { get; set; } = "";
    public double[] Place { get; set; } = [0, 0, 1];
    public JsonArray? Xf { get; set; }   // [quarter turns, mirrored]
    public int[]? Crop { get; set; }
    public double Angle { get; set; }
    public Dictionary<string, double>? Adj { get; set; }

    [JsonIgnore] public int Rot => Xf is [JsonNode r, ..] ? r.GetValue<int>() : 0;
    [JsonIgnore] public bool Flip => Xf is [_, JsonNode f, ..] && f.GetValue<bool>();
}

public sealed class Rule
{
    public string? App { get; set; }      // shown while this exe runs
    public string? Theme { get; set; }    // dark / light
    public string? Desktop { get; set; }  // a virtual desktop's id
    public string? Name { get; set; }     // that desktop's name, for the label
}

public sealed class Preset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public List<SavedLayer> Layers { get; set; } = [];
    public string? Fill { get; set; }     // #rrggbb or blur; null = black
    public bool? Show { get; set; }       // in the slideshow
    public string? Time { get; set; }     // HH:MM for "Time of day"
    public Rule? When { get; set; }
    public bool? Drift { get; set; }
    public string? Daily { get; set; }    // bing / wallhaven / wikimedia: a picture of the day
    public string? Day { get; set; }      // the day of the picture it has
    public bool? Room { get; set; }       // for Desk Labs's room, not for the monitors
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    [JsonIgnore] public string FillOrBlack => Fill ?? "#000000";
}

public sealed class Book
{
    /// <summary>Monitor calibration per display layout: signature → monitor id → x, y, w, h in mm.</summary>
    public Dictionary<string, Dictionary<string, double[]>> Profiles { get; set; } = [];
    public List<Preset> Presets { get; set; } = [];
    public List<string> Library { get; set; } = [];
    public string? Applied { get; set; }
    public List<string> Hidden { get; set; } = [];   // removed by hand: watched folders don't bring them back
    public List<string> Watch { get; set; } = [];
    public SlideshowOptions Rotate { get; set; } = new();
    public GridOptions Grid { get; set; } = new();
    public ApplyOptions Options { get; set; } = new();
    public RoomShape? DeskLabs { get; set; }   // its room as last seen: its wallpapers can be edited while it isn't here

    public sealed class SlideshowOptions { public bool On { get; set; } public double Min { get; set; } = 30; public string Mode { get; set; } = "In order"; public string Unit { get; set; } = "min"; }
    public sealed class GridOptions { public double Step { get; set; } = 10; public bool Snap { get; set; } }
    public sealed class ApplyOptions { public bool Smooth { get; set; } = true; public bool StopWe { get; set; } = true; public bool Lock { get; set; } }
}

/// <summary>
/// The wallpapers half of Display Labs (what Spanwyse was): the saved wallpapers and everything that runs while the
/// window is closed: applying, the slideshow, "show when" rules, the drift, pictures of the day, watched folders and the
/// Ctrl+Alt+arrow hotkeys. The Wallpapers window edits them.
/// </summary>
public sealed class Wallpapers
{
    static readonly string Labs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProtagonistLabs");
    public static readonly string Data = Path.Combine(Labs, "Display Labs", "Wallpapers");
    static readonly string Config = Path.Combine(Data, "wallpapers.json");
    public static readonly string Applied = Path.Combine(Data, "applied");   // the per-monitor pictures Windows is showing
    public static readonly string Thumbs = Path.Combine(Data, "thumbs");
    static readonly string DeskLabsCard = Path.Combine(Labs, "apps", "desklabs.json"), DeskLabsDir = Path.Combine(Data, "desklabs");
    static readonly string DailyDir = Path.Combine(Data, "daily");
    static readonly string OldData = Path.Combine(Labs, "Spanwyse");          // where Spanwyse kept all this

    public static readonly string[] ImageExt = [".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff"];
    public static readonly string[] Modes = ["In order", "Random", "Time of day"];
    public static readonly Dictionary<string, string> DailyNames = new()
    {
        ["bing"] = "Bing image of the day", ["wallhaven"] = "Wallhaven top of the day", ["wikimedia"] = "Wikimedia Commons picture of the day",
    };

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,   // Spanwyse saved the slideshow interval and grid step as text
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public Book B { get; private set; } = new();
    public List<Mon> Mons { get; private set; } = [];
    public string Sig { get; private set; } = "";

    /// <summary>A line for the Wallpapers window's status bar.</summary>
    public event Action<string>? Said;
    /// <summary>A wallpaper is about to be applied: the editor shows it.</summary>
    public event Action<Preset>? Going;
    /// <summary>Labels, thumbnails or the applied mark changed.</summary>
    public event Action? Changed;
    /// <summary>The monitors changed (another display layout).</summary>
    public event Action? LayoutChanged;
    public event Action<List<string>>? LibraryAdded;
    /// <summary>A wallpaper's images were replaced (a new picture of the day): the editor reloads it if it shows it.</summary>
    public event Action<Preset>? Reloaded;

    /// <summary>The editor's loaded layers when it shows this wallpaper (so what you see is what gets applied), else null.</summary>
    public Func<Preset, List<Layer>?>? EditorLayers;
    /// <summary>The editor writes its layers into its wallpaper before saving.</summary>
    public Action? BeforeSave;

    readonly DispatcherTimer slideshow = new(), context = new() { Interval = TimeSpan.FromSeconds(5) }, desktopWatch = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer drift = new() { Interval = TimeSpan.FromSeconds(Art.DriftStep) }, daily = new() { Interval = TimeSpan.FromMinutes(30) };
    readonly DispatcherTimer watched = new() { Interval = TimeSpan.FromSeconds(10) }, displayCalm = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    readonly List<(string Id, string Look, Dictionary<string, string> Files)> rendered = [];   // so switching back is instant
    readonly HashSet<string> fetching = [];
    string? contextKey, contextReturn, desktop;
    bool applying, driftBusy;
    string applyNote = "";
    IntPtr hwnd;
    bool hotkeysHeld;

    public string? Context => contextKey;

    public Wallpapers()
    {
        MoveFromSpanwyse();
        try { B = JsonSerializer.Deserialize<Book>(File.ReadAllText(Config), Json) ?? new(); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Damaged: keep it aside rather than overwrite what may be someone's work.
            try { File.Copy(Config, Config + ".damaged", overwrite: true); } catch (Exception c) when (c is IOException or UnauthorizedAccessException) { }
        }
        Mons = WinBits.DetectMonitors();
        Sig = WinBits.Signature(Mons);
        LoadProfile();
        if (!DeskLabs.Usable(B.DeskLabs)) B.DeskLabs = null;
        FindDeskLabs();
        desktop = WinBits.VirtualDesktops().Current;

        slideshow.Tick += (_, _) => { slideshow.Stop(); Rotate(); };
        context.Tick += (_, _) => CheckContext();
        desktopWatch.Tick += (_, _) =>
        {
            var now = WinBits.VirtualDesktops().Current;
            if (now != desktop) { desktop = now; CheckContext(); }   // switching desktops shouldn't wait for the five-second check
        };
        drift.Tick += (_, _) => DriftTick();
        daily.Tick += (_, _) => CheckDaily();
        watched.Tick += async (_, _) => await ScanWatched();
        displayCalm.Tick += async (_, _) => { displayCalm.Stop(); await DisplayChanged(); };

        Schedule();
        context.Start();
        desktopWatch.Start();
        drift.Start();
        daily.Start();
        watched.Start();
        Later(TimeSpan.FromSeconds(5), CheckDaily);
    }

    static void Later(TimeSpan after, Action what)
    {
        var t = new DispatcherTimer { Interval = after };
        t.Tick += (_, _) => { t.Stop(); what(); };
        t.Start();
    }

    // ===== Saving =====

    public void Save()
    {
        BeforeSave?.Invoke();
        B.Profiles[Sig] = Mons.ToDictionary(m => m.Id, m => (double[])m.Mm.Clone());
        try
        {
            Directory.CreateDirectory(Data);
            File.WriteAllText(Config + ".tmp", JsonSerializer.Serialize(B, Json));
            File.Move(Config + ".tmp", Config, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Said?.Invoke($"Couldn't save the wallpapers: {e.Message}"); }
        RefreshHotkeys();
    }

    void LoadProfile()
    {
        if (!B.Profiles.TryGetValue(Sig, out var prof)) return;
        foreach (var m in Mons)
            if (prof.TryGetValue(m.Id, out var mm) && mm.Length == 4) m.Mm = (double[])mm.Clone();
    }

    /// <summary>
    /// Once: Spanwyse's wallpapers, calibration and pictures move into Display Labs' folder. Copied first, then the config
    /// is written with the pictures of the day pointing at their new place, Windows is pointed at the moved pictures it is
    /// showing (same pictures: nothing changes on screen), and only then is Spanwyse's folder deleted. If copying fails,
    /// nothing is lost and the next start tries again.
    /// </summary>
    static void MoveFromSpanwyse()
    {
        string oldConfig = Path.Combine(OldData, "spanwyse.json");
        if (File.Exists(Config) || !File.Exists(oldConfig)) return;
        string oldApplied = Path.Combine(OldData, "applied") + Path.DirectorySeparatorChar, oldDaily = Path.Combine(OldData, "daily") + Path.DirectorySeparatorChar;
        try
        {
            Directory.CreateDirectory(Data);
            foreach (var dir in new[] { "applied", "daily" }) CopyDir(Path.Combine(OldData, dir), Path.Combine(Data, dir), _ => true);
            // The images' thumbnails carry over; the wallpapers' are drawn again in Display Labs' colours.
            CopyDir(Path.Combine(OldData, "thumbs"), Thumbs, f => Path.GetFileName(f).StartsWith("img_", StringComparison.Ordinal));
            var book = JsonSerializer.Deserialize<Book>(File.ReadAllText(oldConfig), Json) ?? new();
            foreach (var L in book.Presets.SelectMany(p => p.Layers))
                if (L.Path.StartsWith(oldDaily, StringComparison.OrdinalIgnoreCase)) L.Path = Path.Combine(DailyDir, L.Path[oldDaily.Length..]);
            foreach (var p in book.Presets) p.Extra = null;
            File.WriteAllText(Config + ".tmp", JsonSerializer.Serialize(book, Json));
            File.Move(Config + ".tmp", Config);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return; }
        try
        {
            var desk = new WinBits.Desk();
            foreach (var id in desk.Ids())
                if (desk.Get(id) is var shown && shown.StartsWith(oldApplied, StringComparison.OrdinalIgnoreCase))
                    desk.Set(id, Path.Combine(Applied, shown[oldApplied.Length..]));
        }
        catch (COMException) { }   // Windows keeps its cached copy; the next apply points it at the new folder anyway
        try { Directory.Delete(OldData, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try { File.Delete(Path.Combine(Labs, "apps", "spanwyse.json")); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void CopyDir(string from, string to, Func<string, bool> which)
    {
        if (!Directory.Exists(from)) return;
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from).Where(which)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), overwrite: true);
    }

    // ===== Wallpapers =====

    public Preset New(string name)
    {
        var p = new Preset { Name = name };
        B.Presets.Add(p);
        Save();
        return p;
    }

    public void Delete(Preset p)
    {
        B.Presets.Remove(p);
        try { File.Delete(ThumbPath(p.Id)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Save();
    }

    public void Move(Preset p, int d)
    {
        int i = B.Presets.IndexOf(p);
        if (i < 0 || i + d < 0 || i + d >= B.Presets.Count) return;
        B.Presets.RemoveAt(i);
        B.Presets.Insert(i + d, p);
        Save();
    }

    public static string ThumbPath(string id) => Path.Combine(Thumbs, id + ".png");

    /// <summary>The second line of a wallpaper in the list: what it does besides showing.</summary>
    public static string Notes(Preset p)
    {
        var r = p.When;
        return string.Join("  ·  ", new[]
        {
            p.Room == true ? "for Desk Labs" : "",
            p.Daily is { } d ? $"new every day from {char.ToUpperInvariant(d[0])}{d[1..]}" : "",
            p.Show == true ? "▶ slideshow" : "",
            p.Time is { } t ? $"from {t}" : "",
            r?.App is { } a ? $"while {a} runs" : "",
            r?.Theme is { } th ? $"in {th} mode" : "",
            r?.Desktop is not null ? $"on {r.Name}" : "",
            p.Drift == true ? "drifts" : "",
        }.Where(n => n.Length > 0));
    }

    /// <summary>The wallpaper's images, and the entries whose file is gone (kept, so saving doesn't drop them).</summary>
    public static (List<Layer> Layers, List<SavedLayer> Missing) Load(Preset p)
    {
        var layers = new List<Layer>();
        var missing = new List<SavedLayer>();
        foreach (var L in p.Layers)
            try { layers.Add(Art.LoadLayer(L.Path, L.Place, L.Rot, L.Flip, L.Crop, L.Adj, L.Angle)); }
            catch (Exception e) when (Pix.Unreadable(e)) { missing.Add(L); }
        return (layers, missing);
    }

    public static SavedLayer Saved(Layer L) => new()
    {
        Path = L.Path ?? "", Place = (double[])L.Place.Clone(), Xf = [L.Rot, L.Flip], Crop = L.Crop is null ? null : (int[])L.Crop.Clone(), Angle = L.Angle, Adj = new(L.Adj),
    };

    List<Layer> LayersFor(Preset p) => EditorLayers?.Invoke(p) ?? Load(p).Layers;

    public void SetThumb(Preset p, IList<Layer> layers)
    {
        var mons = MonsOf(p);
        var view = Art.FitView(mons.Select(m => m.Mm), 176, 100);
        try
        {
            Directory.CreateDirectory(Thumbs);
            Art.PreviewImage(layers, mons, view, 176, 100, paper: false, fill: p.FillOrBlack).Save(ThumbPath(p.Id));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        Changed?.Invoke();
    }

    // ===== Desk Labs =====

    List<Mon> room = [];

    /// <summary>Desk Labs's card, read again: its room may have changed since (another resolution, a taskbar of another height). Null when it isn't installed.</summary>
    public DeskLabs.Card? FindDeskLabs()
    {
        var card = DeskLabs.Read(DeskLabsCard);
        if (card is not null) B.DeskLabs = card.Room;
        if (B.DeskLabs is { } shape && DeskLabs.Surfaces(shape) is var now && !(room.Count == now.Count && room.Zip(now).All(t => t.First.Mm.SequenceEqual(t.Second.Mm) && t.First.Px.SequenceEqual(t.Second.Px))))
            room = now;
        return card;
    }

    /// <summary>What this wallpaper is laid out on: the monitors, or Desk Labs's floor and walls.</summary>
    public List<Mon> MonsOf(Preset? p) => p?.Room == true && room.Count > 0 ? room : Mons;

    async Task ApplyToDeskLabs(Preset p, IList<Layer> layers)
    {
        if (applying) { Said?.Invoke("Still applying the previous wallpaper…"); return; }
        if (FindDeskLabs() is not { } card) { Said?.Invoke("Desk Labs isn't on this PC: export the two pictures instead (Export ▾)."); return; }
        applying = true;
        try
        {
            Said?.Invoke("Cutting the floor and the walls…");
            var (copies, surfaces, fill) = (layers.Select(L => L.With((double[])L.Place.Clone())).ToList(), room.Select(m => m.Copy()).ToList(), p.FillOrBlack);
            string floor = Path.Combine(DeskLabsDir, "floor.png"), walls = Path.Combine(DeskLabsDir, "walls.png");
            try
            {
                await Task.Run(() =>
                {
                    var cut = DeskLabs.Cut(copies, surfaces, fill);
                    Directory.CreateDirectory(DeskLabsDir);
                    cut.Floor.Save(floor);
                    cut.Walls.Save(walls);
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Said?.Invoke($"Couldn't write the wallpaper's pictures: {e.Message}"); return; }
            Save();
            Said?.Invoke(DeskLabs.Hand(card, floor, walls) is { } wrong ? $"Couldn't start Desk Labs: {wrong}" : $"“{p.Name}” is in Desk Labs now");
        }
        finally { applying = false; }
    }

    // ===== Applying =====

    /// <summary>Shows wallpaper i in the editor (if it is open) and applies it.</summary>
    public async Task Go(int i)
    {
        if (i < 0 || i >= B.Presets.Count) return;
        var p = B.Presets[i];
        Going?.Invoke(p);
        await Apply(p);
    }

    public async Task Apply(Preset p, Dictionary<string, string>? files = null)
    {
        var layers = LayersFor(p);
        if (layers.Count == 0) return;
        if (p.Room == true) { await ApplyToDeskLabs(p, layers); return; }
        files ??= await ShowOnMonitors(p, layers);
        if (files is null) return;
        CleanApplied(KeepFiles(files));
        B.Applied = p.Id;
        if (p.Drift == true) { drift.Stop(); drift.Start(); }   // drift from here, not at the old timer's next tick
        Save();
        Said?.Invoke($"Applied “{p.Name}”{applyNote}");
        Changed?.Invoke();
        var main = Mons.FirstOrDefault(m => m.Px[0] == 0 && m.Px[1] == 0) ?? Mons[0];
        if (B.Options.Lock && files.TryGetValue(main.Id, out var lockFile) && !await WinBits.SetLockScreen(lockFile))
            Said?.Invoke($"Applied “{p.Name}”{applyNote}  (Windows didn't take the lock screen picture)");
    }

    /// <summary>Writes each monitor's picture and hands them to Windows, crossfading from what is shown now. The files, or null on failure.</summary>
    public async Task<Dictionary<string, string>?> ShowOnMonitors(Preset p, IList<Layer> layers, string prefix = "")
    {
        if (applying) { Said?.Invoke("Still applying the previous wallpaper…"); return null; }
        applying = true;
        try
        {
            Said?.Invoke("Applying…");
            string note = B.Options.StopWe && WinBits.StopWallpaperEngine() ? "  (Wallpaper Engine stopped)" : "";
            string look = JsonSerializer.Serialize(new
            {
                l = layers.Select(L => new object?[] { L.Path, L.Place, L.Rot, L.Flip, L.Crop, L.Angle, L.Adj }), f = p.FillOrBlack, m = Mons.Select(m => m.Mm), Sig,
            });
            int cached = prefix.Length == 0 ? rendered.FindIndex(r => r.Id == p.Id) : -1;
            Dictionary<string, string> files;
            if (cached >= 0 && rendered[cached].Look == look && rendered[cached].Files.Values.All(File.Exists)) files = rendered[cached].Files;
            else
            {
                var mons = Mons.Select(m => m.Copy()).ToList();
                var copies = layers.Select(L => L.With((double[])L.Place.Clone())).ToList();
                string fill = p.FillOrBlack;
                try { files = await Task.Run(() => WriteMonitorImages(copies, mons, fill, prefix, jpeg: false)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Said?.Invoke($"Couldn't write the wallpaper's pictures: {e.Message}"); return null; }
                if (prefix.Length == 0)
                {
                    rendered.RemoveAll(r => r.Id == p.Id);
                    rendered.Add((p.Id, look, files));
                    while (rendered.Count > 6) rendered.RemoveAt(0);   // a few wallpapers' worth, about 30 MB each
                }
            }
            var cover = new List<System.Windows.Window>();
            List<string> unknown;
            try
            {
                var desk = new WinBits.Desk();
                if (B.Options.Smooth) cover = WinBits.FadeCover(Mons, desk.Snapshot().Paths);
                unknown = desk.Show(files);
            }
            catch (COMException e)
            {
                foreach (var w in cover) w.Close();
                Said?.Invoke($"Windows refused to change the wallpaper: {e.Message}");
                return null;
            }
            WinBits.FadeOut(cover);
            applyNote = note;
            if (unknown.Count > 0) Said?.Invoke($"Windows doesn't know {unknown.Count} monitor(s); try again after replugging.");
            return files;
        }
        finally { applying = false; }
    }

    /// <summary>One picture per monitor in the applied folder, under a fresh name each time (Windows caches by path).</summary>
    static Dictionary<string, string> WriteMonitorImages(IList<Layer> layers, IList<Mon> mons, string fill, string prefix, bool jpeg)
    {
        Directory.CreateDirectory(Applied);
        string stamp = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
        var files = new Dictionary<string, string>();
        foreach (var m in mons)
        {
            string path = Path.Combine(Applied, $"{prefix}{m.Name}_{stamp}.{(jpeg ? "jpg" : "png")}");
            Art.MonitorImage(layers, m, fill).Save(path, jpeg);
            files[m.Id] = path;
        }
        return files;
    }

    /// <summary>Generated pictures to keep: the ones on screen and the ones kept for switching back.</summary>
    List<string> KeepFiles(Dictionary<string, string> files) => [.. files.Values, .. rendered.SelectMany(r => r.Files.Values)];

    /// <summary>Deletes older generated pictures, keeping the ones Windows shows.</summary>
    static void CleanApplied(List<string> keep)
    {
        if (!Directory.Exists(Applied)) return;
        foreach (var f in Directory.EnumerateFiles(Applied))
            if (!keep.Contains(f, StringComparer.OrdinalIgnoreCase))
                try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // still open somewhere: next time
    }

    // ===== Slideshow and hotkeys =====

    /// <summary>The wallpapers the slideshow and the hotkeys cycle through: the ▶ ones, else all (Desk Labs's aren't for the monitors).</summary>
    List<int> Pool()
    {
        var marked = B.Presets.Select((p, i) => (p, i)).Where(t => t.p.Show == true).Select(t => t.i).ToList();
        return marked.Count > 0 ? marked : Enumerable.Range(0, B.Presets.Count).Where(i => B.Presets[i].Room != true).ToList();
    }

    public async Task Step(int d)
    {
        var pool = Pool();
        if (pool.Count == 0) return;
        int at = pool.FindIndex(i => B.Presets[i].Id == B.Applied);
        if (at < 0) at = d > 0 ? -1 : 0;
        await Go(pool[((at + d) % pool.Count + pool.Count) % pool.Count]);
    }

    /// <summary>The slideshow interval (at least 5 s: writing and fading take a moment), or null if unusable.</summary>
    TimeSpan? Interval()
    {
        double n = B.Rotate.Min;
        if (!(n > 0)) return null;
        double mult = B.Rotate.Unit switch { "sec" => 1, "h" => 3600, _ => 60 };
        return TimeSpan.FromSeconds(Math.Max(n * mult, 5));
    }

    public void Schedule()
    {
        slideshow.Stop();
        if (!B.Rotate.On) return;
        if (B.Rotate.Mode == "Time of day") { slideshow.Interval = TimeSpan.FromSeconds(1); slideshow.Start(); return; }
        if (Interval() is { } t) { slideshow.Interval = t; slideshow.Start(); }
    }

    void Rotate()
    {
        string mode = B.Rotate.Mode;
        if (contextKey is not null and not "recheck")   // a "show when" rule holds: it wins; look again later
        {
            slideshow.Interval = mode == "Time of day" ? TimeSpan.FromSeconds(30) : Interval() ?? TimeSpan.FromMinutes(1);
            slideshow.Start();
            return;
        }
        if (mode == "Time of day")
        {
            int i = Art.PickByTime(B.Presets, DateTime.Now.ToString("HH:mm"));
            if (i >= 0 && B.Presets[i].Id != B.Applied) _ = Go(i);
            slideshow.Interval = TimeSpan.FromSeconds(30);
            slideshow.Start();
            return;
        }
        var pool = Pool();
        if (pool.Count > 0)
        {
            if (mode == "Random")
            {
                var others = pool.Where(i => B.Presets[i].Id != B.Applied).ToList();
                var from = others.Count > 0 ? others : pool;
                _ = Go(from[Random.Shared.Next(from.Count)]);
            }
            else _ = Step(1);
        }
        Schedule();
    }

    /// <summary>The window that receives the hotkeys and display changes (Display Labs' main window).</summary>
    public void Attach(IntPtr window)
    {
        hwnd = window;
        HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
        {
            if (msg == 0x312 && wp is 1 or 2) { _ = Step(wp == 1 ? 1 : -1); handled = true; }   // WM_HOTKEY
            else if (msg == 0x7E) { displayCalm.Stop(); displayCalm.Start(); }   // WM_DISPLAYCHANGE comes in bursts
            return 0;
        });
        RefreshHotkeys();
    }

    /// <summary>Ctrl+Alt+← and → are held only once there is a wallpaper to switch to, so nobody else's are taken for nothing.</summary>
    void RefreshHotkeys()
    {
        if (hwnd == 0 || hotkeysHeld || B.Presets.Count == 0) return;
        hotkeysHeld = true;
        var held = new[] { (1, 0x27, "→", "Ctrl+Alt+Right", "Next wallpaper"), (2, 0x25, "←", "Ctrl+Alt+Left", "Previous wallpaper") }
            .Select(k => (k.Item3, k.Item4, k.Item5, Ok: RegisterHotKey(hwnd, k.Item1, 0x1 | 0x2 | 0x4000, k.Item2))).ToList();   // ALT | CONTROL | NOREPEAT
        WriteCard(held.Select(h => (h.Item2, h.Item3, h.Ok)));
        var failed = held.Where(h => !h.Ok).Select(h => h.Item1).ToList();
        if (failed.Count > 0) Said?.Invoke($"Ctrl+Alt+{string.Join("/", failed)} is taken by another app; those hotkeys are off.");
    }

    /// <summary>The card the other Protagonist Labs apps read (HotkeyScan names whoever holds a hotkey).</summary>
    static void WriteCard(IEnumerable<(string Combo, string Does, bool Ok)> hotkeys)
    {
        var card = new
        {
            schema = 1, updated = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), id = "displaylabs", name = "Display Labs", version = Updater.Current.ToString(),
            exe = Environment.ProcessPath, data = Path.GetDirectoryName(Data), edition = "free", paid = false, page = "https://protagonistlabs.app/displaylabs/",
            commands = new { }, hotkeys = hotkeys.Select(h => new { combo = h.Combo, does = h.Does, registered = h.Ok }),
        };
        string path = Path.Combine(Labs, "apps", "displaylabs.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(card, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Quit()
    {
        Save();
        if (hotkeysHeld) { UnregisterHotKey(hwnd, 1); UnregisterHotKey(hwnd, 2); }
    }

    // ===== "Show when" rules =====

    /// <summary>Evaluate the rules again at the next check even if nothing else changed (one was just edited).</summary>
    public void Recheck() => contextKey = "recheck";

    /// <summary>
    /// If a rule starts or stops holding, switch wallpapers (and, when it stops, go back to the one shown before). Only
    /// changes act, so a wallpaper picked by hand isn't overridden.
    /// </summary>
    void CheckContext()
    {
        if (B.Presets.All(p => p.When is null) && contextKey is null) return;
        int i = Art.ContextMatch(B.Presets, B.Presets.Any(p => p.When?.App is not null) ? WinBits.Processes() : [], WinBits.WindowsDark(), desktop);
        string? key = i >= 0 ? B.Presets[i].Id : null;
        if (key == contextKey) return;
        if (key is not null)
        {
            if (contextKey is null or "recheck") contextReturn = B.Applied;
            if (key != B.Applied) _ = Go(i);
        }
        else if (contextKey is not null and not "recheck")
        {
            int back = B.Presets.FindIndex(p => p.Id == contextReturn);
            if (back >= 0 && B.Presets[back].Id != B.Applied) _ = Go(back);
        }
        contextKey = key;
    }

    // ===== Drift =====

    public void ToggleDrift(Preset p)
    {
        p.Drift = p.Drift == true ? null : true;
        Save();
        Changed?.Invoke();
        if (p.Id != B.Applied) return;
        drift.Stop();
        drift.Interval = TimeSpan.FromSeconds(p.Drift == true ? 1 : Art.DriftStep);
        drift.Start();
        if (p.Drift != true) _ = ApplyQuietly(p, null);
    }

    void DriftTick()
    {
        drift.Interval = TimeSpan.FromSeconds(Art.DriftStep);
        var p = B.Presets.FirstOrDefault(p => p.Id == B.Applied);
        if (p?.Drift == true && !driftBusy) _ = ApplyQuietly(p, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
    }

    /// <summary>The next frame of the drift (or the still picture again), drawn in the background and set without a fade (the step is a few pixels).</summary>
    async Task ApplyQuietly(Preset p, double? driftAt)
    {
        var layers = LayersFor(p);
        if (layers.Count == 0) return;
        var shown = driftAt is { } t ? Art.Drift(layers, Mons, t) : layers.Select(L => L.With((double[])L.Place.Clone())).ToList();
        var mons = Mons.Select(m => m.Copy()).ToList();
        string fill = p.FillOrBlack;
        driftBusy = true;
        Dictionary<string, string> files;
        try { files = await Task.Run(() => WriteMonitorImages(shown, mons, fill, "drift_", jpeg: true)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        finally { driftBusy = false; }
        if (p.Id != B.Applied) return;   // another wallpaper was applied meanwhile
        try { new WinBits.Desk().Show(files); }
        catch (COMException) { return; }
        CleanApplied(KeepFiles(files));
    }

    // ===== Pictures of the day =====

    static string Today => DateTime.Now.ToString("yyyy-MM-dd");

    /// <summary>Wallpapers that don't have today's picture yet go and get it (every half hour).</summary>
    void CheckDaily()
    {
        foreach (var p in B.Presets.ToList())
            if (p.Daily is not null && p.Day != Today) _ = FetchDaily(p);
    }

    /// <summary>Downloads in the background; then fits the picture across the monitors, and shows it if this wallpaper is on screen (or was just added).</summary>
    public async Task FetchDaily(Preset p, bool apply = false)
    {
        if (p.Daily is not { } source || !fetching.Add(p.Id)) return;
        var u = Art.Union(Mons.Select(m => m.Mm));
        double k = Mons.Max(Art.Density);
        (int, int) want = ((int)Math.Round(u[2] * k), (int)Math.Round(u[3] * k));   // the template's size: what the layout needs
        (string Path, string Caption) got;
        try { got = await Task.Run(() => Daily.Fetch(source, want, DailyDir)); }
        catch (Exception e) when (Daily.Failed(e))
        {
            if (apply) Said?.Invoke($"Couldn't get the {DailyNames[source]}; it tries again every half hour.");
            return;
        }
        finally { fetching.Remove(p.Id); }
        if (!B.Presets.Contains(p)) return;   // deleted meanwhile
        Layer L;
        try { L = Art.LoadLayer(got.Path); }
        catch (Exception e) when (Pix.Unreadable(e)) { return; }
        Art.AutoFit(L, Mons);
        p.Layers = [Saved(L)];
        p.Day = Today;
        Reloaded?.Invoke(p);
        SetThumb(p, [L]);
        Save();
        if (apply || p.Id == B.Applied)
        {
            await Go(B.Presets.IndexOf(p));
            Said?.Invoke($"{p.Name}: {got.Caption}");
        }
    }

    // ===== The image list =====

    /// <summary>From the file dialog, dropped from Explorer, or found in a watched folder. Only into the list; returns what is new.</summary>
    public List<string> AddToLibrary(IEnumerable<string> paths, bool byHand = true)
    {
        var known = B.Library.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hidden = B.Hidden.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fresh = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => ImageExt.Contains(Path.GetExtension(p).ToLowerInvariant()) && !known.Contains(p) && (byHand || !hidden.Contains(p))).ToList();
        foreach (var p in fresh)
        {
            B.Hidden.RemoveAll(h => string.Equals(h, p, StringComparison.OrdinalIgnoreCase));
            B.Library.Add(p);
        }
        if (fresh.Count > 0)
        {
            LibraryAdded?.Invoke(fresh);
            Save();
        }
        return fresh;
    }

    public void RemoveFromLibrary(IEnumerable<string> paths)
    {
        foreach (var p in paths.ToList())
        {
            B.Library.Remove(p);
            B.Hidden.Add(p);
        }
        Save();
    }

    public async Task ScanWatched()
    {
        if (B.Watch.Count == 0) return;
        var folders = B.Watch.ToList();
        var found = await Task.Run(() => folders.SelectMany(f =>
        {
            try { return Directory.EnumerateFiles(f, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }   // unplugged drive, folder gone
        }).ToList());
        var fresh = AddToLibrary(found, byHand: false);
        if (fresh.Count > 0) Said?.Invoke($"{fresh.Count} new image(s) from watched folders.");
    }

    // ===== Display layout =====

    /// <summary>Resolution, rotation or the set of monitors changed: switch to that layout's calibration and re-apply the wallpaper for it.</summary>
    async Task DisplayChanged()
    {
        var mons = WinBits.DetectMonitors();
        if (WinBits.Signature(mons) == Sig) return;
        Save();   // keeps the old layout's calibration under its own name
        Mons = mons;
        Sig = WinBits.Signature(mons);
        LoadProfile();
        LayoutChanged?.Invoke();
        int i = B.Presets.FindIndex(p => p.Id == B.Applied);
        if (i < 0) return;
        await Go(i);
        Said?.Invoke($"Display layout changed: re-applied “{B.Presets[i].Name}” for it.");
    }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, int mods, int vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
}

/// <summary>
/// Pictures of the day from Bing, Wallhaven or Wikimedia Commons. What comes back is checked: only the services' own image
/// hosts, a size limit, and it must decode as a picture.
/// </summary>
static class Daily
{
    const int Max = 80 << 20;   // bytes; no wallpaper needs more, and it keeps a bad answer from filling the disk
    // The timeout covers the whole download; a bigger answer than Max is refused while it arrives.
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = Max };

    static Daily() => Http.DefaultRequestHeaders.UserAgent.ParseAdd($"DisplayLabs/{Updater.Current} (+https://protagonistlabs.app/displaylabs/)");   // Wikimedia asks for a contact

    /// <summary>Offline, the service changed its answer, or what came back isn't a picture.</summary>
    public static bool Failed(Exception e) =>
        e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or IndexOutOfRangeException || Pix.Unreadable(e);

    static byte[] Get(string url) => Http.GetByteArrayAsync(url).GetAwaiter().GetResult();

    /// <summary>Today's picture, saved in <paramref name="folder"/>: (path, caption). <paramref name="want"/>: the size in pixels the layout needs.</summary>
    public static (string Path, string Caption) Fetch(string source, (int W, int H) want, string folder)
    {
        string url, caption;
        if (source == "bing")
        {
            using var doc = JsonDocument.Parse(Get("https://www.bing.com/HPImageArchive.aspx?format=js&idx=0&n=1&mkt=en-US"));
            var info = doc.RootElement.GetProperty("images")[0];
            string urlbase = info.GetProperty("urlbase").GetString() ?? "";
            if (!Regex.IsMatch(urlbase, @"^/th\?id=[\w.\-]+$")) throw new InvalidDataException($"unexpected Bing image {urlbase}");
            url = $"https://www.bing.com{urlbase}_UHD.jpg";
            caption = info.TryGetProperty("copyright", out var c) ? c.GetString() ?? "" : "";
        }
        else if (source == "wikimedia")
        {
            using var doc = JsonDocument.Parse(Get("https://api.wikimedia.org/feed/v1/wikipedia/en/featured/" + DateTime.Now.ToString("yyyy/MM/dd")));
            var info = doc.RootElement.GetProperty("image");
            url = (info.GetProperty("image").GetProperty("source").GetString() ?? "").Split('?')[0];
            if (!Regex.IsMatch(url, @"^https://upload\.wikimedia\.org/wikipedia/commons/\w/\w\w/[^/?#]+\.(jpe?g|png)$", RegexOptions.IgnoreCase))
                throw new InvalidDataException($"unexpected Wikimedia image {url}");   // also: a video or a drawing today
            // Commons pictures are free to use with credit: the author and the licence go with the picture.
            string artist = info.TryGetProperty("artist", out var a) && a.TryGetProperty("text", out var t) ? (t.GetString() ?? "").Trim() : "";
            string licence = info.TryGetProperty("license", out var l) && l.TryGetProperty("type", out var lt) ? lt.GetString() ?? "" : "";
            caption = string.Join(" · ", new[] { artist, licence, "Wikimedia Commons" }.Where(s => s.Length > 0));
        }
        else
        {
            const string query = "https://wallhaven.cc/api/v1/search?categories=100&purity=100&ratios=landscape&sorting=toplist&topRange=1d";
            JsonElement First(string q)
            {
                using var doc = JsonDocument.Parse(Get(q));
                var data = doc.RootElement.GetProperty("data");
                return data.GetArrayLength() > 0 ? data[0].Clone() : default;
            }
            var found = First($"{query}&atleast={want.W}x{want.H}");
            if (found.ValueKind != JsonValueKind.Object) found = First(query);
            if (found.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Wallhaven has no picture today");
            url = found.GetProperty("path").GetString() ?? "";
            caption = found.GetProperty("url").GetString() ?? "";
            if (!Regex.IsMatch(url, @"^https://w\.wallhaven\.cc/full/\w+/wallhaven-\w+\.(jpg|png)$")) throw new InvalidDataException($"unexpected Wallhaven image {url}");
        }
        var data = Get(url);
        using (var ms = new MemoryStream(data)) Pix.Decode(ms);   // a picture, and not too many pixels
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"{source}-{DateTime.Now:yyyy-MM-dd}{Path.GetExtension(url)}");
        File.WriteAllBytes(path, data);
        foreach (var old in Directory.EnumerateFiles(folder, source + "-*").Where(f => !f.Equals(path, StringComparison.OrdinalIgnoreCase)).ToList())
            try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // yesterday's isn't needed
        return (path, caption);
    }
}
