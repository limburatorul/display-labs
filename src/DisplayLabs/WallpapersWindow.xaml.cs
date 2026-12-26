using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DisplayLabs;

/// <summary>A row of the wallpaper or image list: thumbnail and two lines.</summary>
public sealed class Item : INotifyPropertyChanged
{
    ImageSource? thumb;
    string line2 = "";
    public Preset? P { get; init; }
    public string? Path { get; init; }
    public string Line1 { get; init; } = "";
    public string Line2 { get => line2; set { line2 = value; PropertyChanged?.Invoke(this, new(nameof(Line2))); } }
    public ImageSource? Thumb { get => thumb; set { thumb = value; PropertyChanged?.Invoke(this, new(nameof(Thumb))); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Line1;   // what screen readers say for the row
}

/// <summary>The layout canvas: the window draws into it.</summary>
public sealed class Surface : FrameworkElement
{
    public Action<DrawingContext>? Paint;
    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));   // the whole area takes the mouse
        Paint?.Invoke(dc);
    }
}

/// <summary>
/// The wallpaper editor (what Spanwyse's window was): monitors laid out in real millimetres, images placed across them,
/// the wallpaper list with its slideshow and rules, and the image list. The engine keeps running when this closes.
/// </summary>
public partial class WallpapersWindow : Window
{
    const string Hint = "Wheel: zoom view  ·  Ctrl+wheel: zoom image (+Shift: fine)  ·  Drag image: move  ·  Corners: resize  ·  Hold Ctrl: no snapping  ·  " +
                        "Empty space / middle button: pan  ·  Right-drag: move monitor (arrows: 1 mm)  ·  Double-click monitor: physical size";
    const string RoomHint = "Desk Labs's room, unfolded: what crosses an edge here goes on round the corner there  ·  Drag an image onto the floor or a wall to fill it, " +
                            "or beside them for the whole room  ·  Wheel: zoom view  ·  Ctrl+wheel: zoom image";
    static readonly string[] Fills = ["Black fill", "Blurred fill", "Custom color…"];
    static readonly string[] Units = ["sec", "min", "h"];

    readonly Wallpapers w;
    Preset? cur;
    List<Layer> layers = [];
    List<SavedLayer> missing = [];
    Layer? active;
    Mon? sel, hover;
    (double X, double Y, double K) view = (0, 0, 1);
    double fitK = 1;

    // dragging: what moves (an image's place or a monitor's mm), where the mouse and it started
    (double[] T, Point Start, double X0, double Y0)? drag;
    (double X, double Y)? resizeAnchor;
    (Point Start, (double X, double Y, double K) View)? pan;
    Snap? pending;   // becomes an undo step once something actually moves
    readonly List<(int Axis, double At)> guides = [];
    readonly List<Snap> undo = [], redo = [];
    DateTime lastStep;
    (double X, double Y)? mouseMm;

    bool fast, adjDirty, quiet;
    readonly DispatcherTimer settleTimer = new() { Interval = TimeSpan.FromMilliseconds(250) }, rotatingTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    string? frameKey;
    BitmapSource? frame;
    Point? libPress;
    bool libDragging;

    sealed record Snap(List<Layer> Layers, List<(double[] Place, int Rot, bool Flip, int[]? Crop, double Angle, Dictionary<string, double> Adj)> States, List<double[]> Mms);

    public WallpapersWindow(Wallpapers engine)
    {
        w = engine;
        InitializeComponent();
        Board.Paint = Draw;
        settleTimer.Tick += (_, _) => Settle();
        rotatingTimer.Tick += (_, _) => { rotatingTimer.Stop(); Board.InvalidateVisual(); };

        quiet = true;
        SlideshowMode.ItemsSource = Wallpapers.Modes;
        SlideshowUnit.ItemsSource = Units;
        SlideshowOn.IsChecked = w.B.Rotate.On;
        SlideshowMode.SelectedItem = Wallpapers.Modes.Contains(w.B.Rotate.Mode) ? w.B.Rotate.Mode : Wallpapers.Modes[0];
        SlideshowUnit.SelectedItem = Units.Contains(w.B.Rotate.Unit) ? w.B.Rotate.Unit : "min";
        SlideshowEvery.Text = w.B.Rotate.Min.ToString(CultureInfo.InvariantCulture);
        GridStep.Text = w.B.Grid.Step.ToString(CultureInfo.InvariantCulture);
        SnapGrid.IsChecked = w.B.Grid.Snap;
        Smooth.IsChecked = w.B.Options.Smooth;
        StopWe.IsChecked = w.B.Options.StopWe;
        LockScreen.IsChecked = w.B.Options.Lock;
        quiet = false;
        foreach (var s in new[] { AngleSlider, BrightnessSlider, ContrastSlider, SaturationSlider })
        {
            s.ValueChanged += (_, e) => SetAdj((string)s.Tag, e.NewValue);
            s.MouseDoubleClick += (_, _) => s.Value = 0;
        }
        Status.Text = Hint;
        if (w.FindDeskLabs() is null) NewRoomButton.Visibility = Visibility.Collapsed;

        w.EditorLayers = p => p == cur ? layers : null;
        w.BeforeSave = () => { if (cur is not null) cur.Layers = [.. layers.Select(Wallpapers.Saved), .. missing]; };
        w.Said += Say;
        w.Changed += RefreshPresets;
        w.Going += ShowPreset;
        w.Reloaded += Reloaded;
        w.LayoutChanged += LayoutChanged;
        w.LibraryAdded += LibraryAdded;

        RefreshPresets();
        ImageList.ItemsSource = new System.Collections.ObjectModel.ObservableCollection<Item>(w.B.Library.Select(ImageItem));
        var first = w.B.Presets.FirstOrDefault(p => p.Id == w.B.Applied) ?? w.B.Presets.FirstOrDefault();
        if (first is not null) ShowPreset(first);
        SyncFill();
    }

    protected override void OnClosed(EventArgs e)
    {
        Store();
        w.EditorLayers = null;
        w.BeforeSave = null;
        w.Said -= Say;
        w.Changed -= RefreshPresets;
        w.Going -= ShowPreset;
        w.Reloaded -= Reloaded;
        w.LayoutChanged -= LayoutChanged;
        w.LibraryAdded -= LibraryAdded;
        settleTimer.Stop();
        rotatingTimer.Stop();
        base.OnClosed(e);
    }

    void Say(string text) => Status.Text = text;

    string Fill => cur?.FillOrBlack ?? "#000000";
    bool Room => cur?.Room == true;
    List<Mon> Mons => w.MonsOf(cur);
    double Step => w.B.Grid.Step >= 1 ? w.B.Grid.Step : 10;

    // ===== The wallpaper list =====

    static ImageSource? LoadThumb(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var b = new BitmapImage();
            b.BeginInit();
            b.UriSource = new Uri(path);
            b.CacheOption = BitmapCacheOption.OnLoad;   // the file is rewritten while shown
            b.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            b.EndInit();
            b.Freeze();
            return b;
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException) { return null; }
    }

    void RefreshPresets()
    {
        var keep = PresetList.SelectedItems.Cast<Item>().Select(i => i.P!.Id).ToHashSet();
        var items = w.B.Presets.Select(p => new Item { P = p, Line1 = p.Name, Line2 = Wallpapers.Notes(p), Thumb = LoadThumb(Wallpapers.ThumbPath(p.Id)) }).ToList();
        quiet = true;
        PresetList.ItemsSource = items;
        foreach (var i in items) if (keep.Contains(i.P!.Id) || (keep.Count == 0 && i.P == cur)) PresetList.SelectedItems.Add(i);
        quiet = false;
        // Wallpapers moved over from Spanwyse have no thumbnail yet: drawn once, quietly.
        var noThumb = items.Where(i => i.Thumb is null && i.P!.Layers.Count > 0).Select(i => i.P!).ToList();
        if (noThumb.Count > 0)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                foreach (var p in noThumb)
                    if (!File.Exists(Wallpapers.ThumbPath(p.Id))) w.SetThumb(p, p == cur ? layers : Wallpapers.Load(p).Layers);
            });
    }

    Item? ItemOf(Preset p) => PresetList.Items.Cast<Item>().FirstOrDefault(i => i.P == p);

    /// <summary>Selects the wallpaper in the list and loads it into the editor.</summary>
    void ShowPreset(Preset p)
    {
        if (ItemOf(p) is { } item)
        {
            quiet = true;
            PresetList.SelectedItems.Clear();
            PresetList.SelectedItem = item;
            PresetList.ScrollIntoView(item);
            quiet = false;
        }
        Select(p);
    }

    void PresetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (quiet) return;
        // With several selected, the one clicked last.
        var p = (e.AddedItems.Count > 0 ? e.AddedItems[^1] as Item : PresetList.SelectedItem as Item)?.P;
        if (p is not null) Select(p);
    }

    void Select(Preset p)
    {
        if (p == cur) return;
        Store();
        var before = Mons;
        cur = p;
        if (Room) w.FindDeskLabs();
        (layers, missing) = Wallpapers.Load(p);
        active = layers.LastOrDefault();
        undo.Clear();
        redo.Clear();
        SyncFill();
        Status.Text = missing.Count > 0 ? "Missing: " + string.Join(", ", missing.Select(L => L.Path)) : Room ? RoomHint : Hint;
        ApplyButton.Content = Room ? "Apply to Desk Labs" : "Apply wallpaper";
        ApplyButton.ToolTip = Room ? "Cut the floor and the walls and show them in Desk Labs" : "Set this wallpaper across all monitors";
        PreviewButton.Visibility = Room ? Visibility.Collapsed : Visibility.Visible;
        if (Mons != before) { sel = hover = null; FitView(); }
        Redraw();
    }

    void Reloaded(Preset p)
    {
        if (p != cur) return;
        (layers, missing) = Wallpapers.Load(p);
        active = layers.LastOrDefault();
        undo.Clear();
        redo.Clear();
        Redraw();
    }

    void LayoutChanged()
    {
        sel = hover = null;
        undo.Clear();   // the steps hold the old layout's monitors
        redo.Clear();
        FitView();
    }

    /// <summary>The editor into its wallpaper (images and thumbnail), and everything to disk.</summary>
    void Store()
    {
        if (cur is not null) w.SetThumb(cur, layers);
        w.Save();
    }

    List<Preset> Chosen() => PresetList.SelectedItems.Cast<Item>().Select(i => i.P!).ToList();

    void New_Click(object sender, RoutedEventArgs e) => NewPreset();

    Preset? NewPreset(string? name = null)
    {
        name ??= Ask("New wallpaper", "Name");
        if (string.IsNullOrEmpty(name)) return null;
        var p = w.New(name);
        RefreshPresets();
        ShowPreset(p);
        return p;
    }

    void NewRoom_Click(object sender, RoutedEventArgs e)
    {
        if (w.FindDeskLabs() is null) { Status.Text = "Desk Labs isn't on this PC, or hasn't run since it learned to work with Display Labs."; return; }
        var name = Ask("New wallpaper for Desk Labs", "Name");
        if (string.IsNullOrEmpty(name)) return;
        var p = w.New(name);
        p.Room = true;
        w.Save();
        RefreshPresets();
        ShowPreset(p);
    }

    void Rename_Click(object sender, RoutedEventArgs e) => Rename();

    void Rename()
    {
        if (cur is null) return;
        var name = Ask("Rename wallpaper", "Name", cur.Name);
        if (string.IsNullOrEmpty(name)) return;
        cur.Name = name;
        w.Save();
        RefreshPresets();
    }

    void Delete_Click(object sender, RoutedEventArgs e) => DeletePreset();

    void DeletePreset()
    {
        if (cur is null) return;
        var ask = MakeDialog("Delete wallpaper", $"Delete “{cur.Name}”? The image files stay on disk.", new FrameworkElement(), "Delete", "Cancel");
        ask.Loaded += (_, _) => FocusCancel(ask);   // Enter keeps the wallpaper
        if (ask.ShowDialog() != true) return;
        var gone = cur;
        cur = null;
        layers = [];
        missing = [];
        active = null;
        w.Delete(gone);
        RefreshPresets();
        Redraw();
    }

    void Up_Click(object sender, RoutedEventArgs e) => MovePreset(-1);
    void Down_Click(object sender, RoutedEventArgs e) => MovePreset(1);

    void MovePreset(int d)
    {
        if (cur is null) return;
        w.Move(cur, d);
        RefreshPresets();
        if (ItemOf(cur) is { } i) { quiet = true; PresetList.SelectedItems.Clear(); PresetList.SelectedItem = i; quiet = false; PresetList.ScrollIntoView(i); }
    }

    async void PresetList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && cur is not null) await ApplyCurrent();
    }

    async void PresetList_KeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (e.Key == Key.Enter) await ApplyCurrent();
        else if (e.Key == Key.F2) Rename();
        else if (e.Key == Key.Delete) DeletePreset();
        else if (ctrl && e.Key == Key.Up) MovePreset(-1);
        else if (ctrl && e.Key == Key.Down) MovePreset(1);
        else return;
        e.Handled = true;
    }

    void PresetList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Right-click inside a multi-selection keeps it; elsewhere it selects that row.
        if (ItemsControl.ContainerFromElement(PresetList, (DependencyObject)e.OriginalSource) is ListBoxItem row && !row.IsSelected)
        {
            PresetList.SelectedItems.Clear();
            row.IsSelected = true;
        }
    }

    void PresetList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var chosen = Chosen();
        if (cur is null || chosen.Count == 0) { e.Handled = true; return; }
        var p = cur;
        var m = PresetList.ContextMenu!;
        m.Items.Clear();
        Add(m.Items, "Apply", async () => await ApplyCurrent()).FontWeight = FontWeights.SemiBold;
        if (!Room)
        {
            Add(m.Items, "Preview on monitors", async () => await Preview());
            m.Items.Add(new Separator());
            AddShowing(m, p, chosen.Where(c => c.Room != true).ToList());
        }
        m.Items.Add(new Separator());
        Add(m.Items, "Rename…", Rename).InputGestureText = "F2";
        Add(m.Items, "Delete", DeletePreset).InputGestureText = "Del";
    }

    /// <summary>When a wallpaper for the monitors shows by itself: slideshow, rules, drift.</summary>
    void AddShowing(ContextMenu m, Preset p, List<Preset> chosen)
    {
        string many = chosen.Count > 1 ? $" ({chosen.Count})" : "";
        bool allShown = chosen.All(c => c.Show == true);
        Add(m.Items, (allShown ? "Remove from slideshow" : "Add to slideshow") + many, () =>
        {
            foreach (var c in chosen) c.Show = allShown ? null : true;
            w.Save();
            RefreshPresets();
        });
        Add(m.Items, "Start time for “Time of day”…", SetTime);
        Add(m.Items, "Show when an app runs / dark mode…", SetRule);
        var desks = new MenuItem { Header = "Show on a virtual desktop" };
        var (all, _) = WinBits.VirtualDesktops();
        if (all.Count < 2) desks.Items.Add(new MenuItem { Header = "Only one virtual desktop: add one with Win+Ctrl+D", IsEnabled = false });
        foreach (var (id, name) in all)
            Add(desks.Items, (p.When?.Desktop == id ? "● " : "    ") + name, () => SetDesktop(p, new Rule { Desktop = id, Name = name }));
        if (p.When?.Desktop is not null)
        {
            desks.Items.Add(new Separator());
            Add(desks.Items, "Not tied to a desktop", () => SetDesktop(p, null));
        }
        m.Items.Add(desks);
        Add(m.Items, p.Drift == true ? "Stop the slow drift" : "Slow drift (pan and zoom)", () => w.ToggleDrift(p));
    }

    static MenuItem Add(ItemCollection items, string header, Action does)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) => does();
        items.Add(mi);
        return mi;
    }

    void SetTime()
    {
        if (cur is null) return;
        var txt = Ask("Start time", "Show this wallpaper from (HH:MM, 24h). Leave empty to clear.", cur.Time ?? "");
        if (txt is null) return;
        var hm = Regex.Match(txt, @"^(\d{1,2}):(\d{2})$");
        if (txt.Length > 0 && !(hm.Success && int.Parse(hm.Groups[1].Value) < 24 && int.Parse(hm.Groups[2].Value) < 60))
        {
            Status.Text = $"“{txt}” is not a time like 07:30 or 19:00.";
            return;
        }
        cur.Time = txt.Length > 0 ? $"{int.Parse(hm.Groups[1].Value):00}:{hm.Groups[2].Value}" : null;
        w.Save();
        RefreshPresets();
    }

    /// <summary>"Show when": an app's exe name (shown while it runs) or dark / light (the Windows theme).</summary>
    void SetRule()
    {
        if (cur is null) return;
        var txt = Ask("Show when", "Show this wallpaper while an app runs (its exe, e.g. Photoshop.exe),\nor type dark / light for the Windows theme. Leave empty to clear.",
                      cur.When?.App ?? cur.When?.Theme ?? "");
        if (txt is null) return;
        if (txt.Length == 0) cur.When = null;
        else if (txt.ToLowerInvariant() is "dark" or "light") cur.When = new Rule { Theme = txt.ToLowerInvariant() };
        else if (Regex.IsMatch(txt, @"^[^\\/:*?""<>|]+$")) cur.When = new Rule { App = txt.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? txt : txt + ".exe" };
        else
        {
            Status.Text = $"“{txt}” isn't an exe name; use just the file name, e.g. Photoshop.exe.";
            return;
        }
        w.Save();
        w.Recheck();
        RefreshPresets();
    }

    void SetDesktop(Preset p, Rule? rule)
    {
        p.When = rule;   // replaces the wallpaper's other rule
        w.Save();
        w.Recheck();
        RefreshPresets();
    }

    // ===== Slideshow and options =====

    void Slideshow_Changed(object sender, RoutedEventArgs e)
    {
        if (quiet || SlideshowMode is null || SlideshowUnit is null) return;
        w.B.Rotate.On = SlideshowOn.IsChecked == true;
        w.B.Rotate.Mode = SlideshowMode.SelectedItem as string ?? Wallpapers.Modes[0];
        w.B.Rotate.Unit = SlideshowUnit.SelectedItem as string ?? "min";
        w.B.Rotate.Min = double.TryParse(SlideshowEvery.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0;   // 0 = not usable: no slideshow
        w.Save();
        w.Schedule();
    }

    void Options_Click(object sender, RoutedEventArgs e)
    {
        w.B.Options.Smooth = Smooth.IsChecked == true;
        w.B.Options.StopWe = StopWe.IsChecked == true;
        w.B.Options.Lock = LockScreen.IsChecked == true;
        w.Save();
    }

    void GridStep_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (quiet) return;
        if (double.TryParse(GridStep.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 1) w.B.Grid.Step = v;
        Redraw();
    }

    void SnapGrid_Click(object sender, RoutedEventArgs e)
    {
        w.B.Grid.Snap = SnapGrid.IsChecked == true;
        w.Save();
    }

    void Loupe_Click(object sender, RoutedEventArgs e) => Redraw();

    void SyncFill()
    {
        quiet = true;
        string f = Fill;
        var items = new List<string> { Fills[0], Fills[1] };
        if (f.StartsWith('#') && f != "#000000") items.Add($"Color {f}");
        items.Add(Fills[2]);
        FillBox.ItemsSource = items;
        FillBox.SelectedItem = f == "#000000" ? Fills[0] : f == "blur" ? Fills[1] : $"Color {f}";
        quiet = false;
    }

    void FillBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (quiet) return;
        if (cur is null) { SyncFill(); return; }
        var choice = FillBox.SelectedItem as string;
        if (choice == Fills[2])
        {
            if (PickColor(Fill.StartsWith('#') ? Fill : "#000000") is not { } color) { SyncFill(); return; }
            cur.Fill = color;
        }
        else if (choice == Fills[1]) cur.Fill = "blur";
        else if (choice == Fills[0]) cur.Fill = null;
        else return;   // the custom colour already chosen
        SyncFill();
        Redraw();
        Store();
    }

    // ===== Applying, preview, export =====

    void Apply_Click(object sender, RoutedEventArgs e) => _ = ApplyCurrent();

    async Task ApplyCurrent()
    {
        if (cur is null || layers.Count == 0) return;
        await w.Apply(cur);
    }

    void Preview_Click(object sender, RoutedEventArgs e) => _ = Preview();

    /// <summary>Shows the wallpaper on the real monitors for 15 s; keep it, or put the previous one back.</summary>
    async Task Preview()
    {
        if (cur is null || layers.Count == 0) return;
        var p = cur;
        (int, Dictionary<string, string>) before;
        try { before = new WinBits.Desk().Snapshot(); }
        catch (COMException e) { Status.Text = $"Can't read the current wallpaper: {e.Message}"; return; }
        var files = await w.ShowOnMonitors(p, layers, "preview_");
        if (files is null) return;

        int left = 15;
        var text = new TextBlock { Foreground = (Brush)FindResource("Text2"), Margin = new Thickness(0, 4, 0, 0) };
        var d = MakeDialog("Preview", "Look at your monitors. Keep this wallpaper?", text, "Keep", "Go back");
        d.Topmost = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Tick() { if (left <= 0) d.Close(); else text.Text = $"Going back in {left--} s"; }
        timer.Tick += (_, _) => Tick();
        Tick();
        timer.Start();
        bool keep = d.ShowDialog() == true;
        timer.Stop();
        if (keep) { await w.Apply(p, files); return; }
        var cover = w.B.Options.Smooth ? WinBits.FadeCover(w.Mons, files) : [];
        try
        {
            new WinBits.Desk().Restore(before);
            Status.Text = "Preview ended; previous wallpaper restored.";
        }
        catch (COMException e) { Status.Text = $"Couldn't restore the previous wallpaper: {e.Message}"; }
        WinBits.FadeOut(cover);
        foreach (var f in files.Values)
            try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void Export_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = ExportButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (layers.Count > 0 && Room) Add(m.Items, "Floor and walls, for Desk Labs…", () => _ = ExportRoom());
        else if (layers.Count > 0)
        {
            Add(m.Items, "Combined image (whole desktop)…", () => _ = ExportCombined());
            Add(m.Items, "One image per monitor…", () => _ = ExportPerMonitor());
            m.Items.Add(new Separator());
        }
        Add(m.Items, "Template to paint on (this layout)…", () => _ = ExportTemplate());
        m.IsOpen = true;
    }

    string SafeName => Regex.Replace(cur?.Name ?? "Wallpaper", @"[\\/:*?""<>|]", "_");

    /// <summary>Copies of the images, so drawing in the background doesn't race the editor.</summary>
    List<Layer> Copies() => layers.Select(L => L.With((double[])L.Place.Clone())).ToList();

    async Task Export(string done, Action work)
    {
        Status.Text = "Exporting…";
        try { await Task.Run(work); Status.Text = done; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ExternalException) { Status.Text = $"Couldn't export: {e.Message}"; }
    }

    async Task ExportCombined()
    {
        var u = Art.Union(Mons.Select(m => m.Px.Select(v => (double)v).ToArray()));
        var d = new SaveFileDialog { FileName = $"{SafeName} {u[2]}x{u[3]}.png", DefaultExt = ".png", Filter = "PNG|*.png|JPEG|*.jpg" };
        if (d.ShowDialog(this) != true) return;
        var (copies, mons, fill, path) = (Copies(), Mons.Select(m => m.Copy()).ToList(), Fill, d.FileName);
        bool jpeg = Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg";
        await Export($"Exported {path}", () => Art.Compose(copies, mons, fill).Save(path, jpeg));
    }

    /// <summary>Each monitor's part at its native resolution: a matching set to use anywhere.</summary>
    async Task ExportPerMonitor()
    {
        var d = new OpenFolderDialog { Title = "Export one image per monitor into…" };
        if (d.ShowDialog(this) != true) return;
        var (copies, mons, fill, folder, name) = (Copies(), Mons.Select(m => m.Copy()).OrderBy(m => m.Px[0]).ToList(), Fill, d.FolderName, SafeName);
        await Export($"Exported {mons.Count} images to {folder}", () =>
        {
            foreach (var m in mons)
                Art.MonitorImage(copies, m, fill).Save(Path.Combine(folder, $"{name} - {m.Name} {m.Px[2]}x{m.Px[3]}.png"));
        });
    }

    /// <summary>The two pictures Desk Labs takes, to choose in its settings or give away.</summary>
    async Task ExportRoom()
    {
        var d = new OpenFolderDialog { Title = "Export the floor and the walls into…" };
        if (d.ShowDialog(this) != true) return;
        var (copies, room, fill, to) = (Copies(), Mons.Select(m => m.Copy()).ToList(), Fill, Path.Combine(d.FolderName, SafeName));
        await Export($"Exported the floor and the walls to {d.FolderName}", () =>
        {
            var (floor, walls) = DeskLabs.Cut(copies, room, fill);
            floor.Save($"{to} - floor {floor.W}x{floor.H}.png");
            walls.Save($"{to} - walls {walls.W}x{walls.H}.png");
        });
    }

    async Task ExportTemplate()
    {
        var mons = Mons.Select(m => m.Copy()).ToList();
        var u = Art.Union(mons.Select(m => m.Mm));
        double k = mons.Max(Art.Density);
        var d = new SaveFileDialog { FileName = $"Display Labs template {(int)Math.Round(u[2] * k)}x{(int)Math.Round(u[3] * k)}.png", DefaultExt = ".png", Filter = "PNG|*.png" };
        if (d.ShowDialog(this) != true) return;
        string path = d.FileName;
        await Export($"Saved {path}. Paint over it at this size, then place the result with no monitor selected (double-click it in the list): it lands exactly on the layout.",
                     () => Art.Template(mons).Save(path));
    }

    // ===== The image list =====

    static string ThumbKey(string path) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(path)))[..12];   // the names Spanwyse used

    Item ImageItem(string path)
    {
        var item = new Item { Path = path, Line1 = Path.GetFileName(path), Line2 = "" };
        string thumb = Wallpapers.ThumbPath("img_" + ThumbKey(path));
        Task.Run(() =>
        {
            try
            {
                var (W, H) = Pix.Measure(path);
                if (!File.Exists(thumb))
                {
                    var img = Pix.Load(path);
                    double k = Math.Min(Math.Min(176.0 / img.W, 100.0 / img.H), 1);
                    Directory.CreateDirectory(Wallpapers.Thumbs);
                    img.Resized(Math.Max((int)Math.Round(img.W * k), 1), Math.Max((int)Math.Round(img.H * k), 1), System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic).Save(thumb);
                }
                var src = LoadThumb(thumb);
                Dispatcher.BeginInvoke(() => { item.Line2 = $"{W} × {H}"; item.Thumb = src; });
            }
            catch (Exception e) when (Pix.Unreadable(e)) { Dispatcher.BeginInvoke(() => item.Line2 = "missing"); }
        });
        return item;
    }

    System.Collections.ObjectModel.ObservableCollection<Item> Images => (System.Collections.ObjectModel.ObservableCollection<Item>)ImageList.ItemsSource;

    void LibraryAdded(List<string> paths)
    {
        foreach (var p in paths) Images.Add(ImageItem(p));
        ImageList.ScrollIntoView(Images[^1]);
    }

    List<string> ChosenImages() => ImageList.SelectedItems.Cast<Item>().Select(i => i.Path!).ToList();

    void AddImages_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Multiselect = true, Filter = "Images|" + string.Join(";", Wallpapers.ImageExt.Select(x => "*" + x)) };
        if (d.ShowDialog(this) == true) w.AddToLibrary(d.FileNames);
    }

    void RemoveImages_Click(object sender, RoutedEventArgs e) => RemoveImages();

    void RemoveImages()
    {
        var chosen = ImageList.SelectedItems.Cast<Item>().ToList();
        w.RemoveFromLibrary(chosen.Select(i => i.Path!));
        foreach (var i in chosen) Images.Remove(i);
    }

    void Place_Click(object sender, RoutedEventArgs e) => PlaceImages(ChosenImages());
    void ImageList_MouseDoubleClick(object sender, MouseButtonEventArgs e) { if (e.ChangedButton == MouseButton.Left) PlaceImages(ChosenImages()); }

    void ImageList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) PlaceImages(ChosenImages());
        else if (e.Key == Key.Delete) RemoveImages();
        else return;
        e.Handled = true;
    }

    void Watch_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = WatchButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var f in w.B.Watch.ToList())
            Add(m.Items, $"✕   {f}", () => { w.B.Watch.Remove(f); w.Save(); }).ToolTip = "Stop watching this folder";
        if (w.B.Watch.Count > 0) m.Items.Add(new Separator());
        Add(m.Items, "Watch a folder…", async () =>
        {
            var d = new OpenFolderDialog { Title = "Watch a folder for new images" };
            if (d.ShowDialog(this) != true) return;
            string f = Path.GetFullPath(d.FolderName);
            if (w.B.Watch.Contains(f, StringComparer.OrdinalIgnoreCase)) return;
            w.B.Watch.Add(f);
            w.Save();
            await w.ScanWatched();
        });
        m.IsOpen = true;
    }

    void Daily_Click(object sender, RoutedEventArgs e)
    {
        var m = new ContextMenu { PlacementTarget = DailyButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (source, name) in Wallpapers.DailyNames) Add(m.Items, name, () => AddDaily(source));
        m.IsOpen = true;
    }

    /// <summary>A wallpaper that gets the source's picture of the day, fitted across all monitors; applied once today's picture is in.</summary>
    void AddDaily(string source)
    {
        var p = w.B.Presets.FirstOrDefault(p => p.Daily == source);
        if (p is not null) ShowPreset(p);
        else
        {
            p = NewPreset(Wallpapers.DailyNames[source]);
            if (p is null) return;
            p.Daily = source;
            w.Save();
            RefreshPresets();
        }
        p.Day = null;   // fetch now, even if today's picture is already in
        Status.Text = $"Getting the {Wallpapers.DailyNames[source]}…";
        _ = w.FetchDaily(p, apply: true);
    }

    // dragging from the list onto the canvas: on a monitor the image covers it exactly, elsewhere all of them
    void ImageList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => libPress = e.GetPosition(this);

    void ImageList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (libPress is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var now = e.GetPosition(this);
        if (!libDragging && Math.Abs(now.X - start.X) + Math.Abs(now.Y - start.Y) < 8) return;
        libDragging = true;
        Mouse.OverrideCursor = Cursors.Cross;
        var h = DropTarget(e).Mon;
        if (h != hover) { hover = h; Redraw(); }
    }

    void ImageList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool was = libDragging;
        libPress = null;
        libDragging = false;
        hover = null;
        Mouse.OverrideCursor = null;
        if (!was) return;
        var (onBoard, mon) = DropTarget(e);
        if (onBoard) PlaceImages(ChosenImages(), mon);
        else Redraw();
    }

    (bool OnBoard, Mon? Mon) DropTarget(MouseEventArgs e)
    {
        var p = e.GetPosition(Board);
        if (p.X < 0 || p.Y < 0 || p.X > Board.ActualWidth || p.Y > Board.ActualHeight) return (false, null);
        return (true, Mons.LastOrDefault(m => Inside(p, m.Mm)));
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) w.AddToLibrary(files);
    }

    // ===== Images in the current wallpaper =====

    /// <summary>Puts library images into the layout. Several at once = one per monitor, left to right.</summary>
    void PlaceImages(List<string> paths, Mon? target = null)
    {
        if (paths.Count == 0 || (cur is null && NewPreset(Path.GetFileNameWithoutExtension(paths[0])) is null)) return;
        Checkpoint();
        var leftToRight = Mons.OrderBy(m => m.Px[0]).ToList();
        for (int i = 0; i < paths.Count; i++)
        {
            Layer L;
            try { L = Art.LoadLayer(paths[i]); }
            catch (Exception e) when (Pix.Unreadable(e)) { Status.Text = $"Could not open {paths[i]}: {e.Message}"; continue; }
            if (paths.Count > 1) Art.Cover(L, leftToRight[i % leftToRight.Count].Mm);
            else if ((target ?? sel) is { } m) Art.Cover(L, m.Mm);
            else Art.AutoFit(L, Mons);
            layers.Add(L);
            active = L;
        }
        Redraw();
        Store();
    }

    void RemoveLayer_Click(object sender, RoutedEventArgs e) => RemoveLayer();

    void RemoveLayer()
    {
        if (active is null) return;
        Checkpoint();
        layers.Remove(active);
        active = layers.LastOrDefault();
        Redraw();
        Store();
    }

    /// <summary>The selected image covers the selected monitor, or all of them (placed to show the most of the picture).</summary>
    void FitImage_Click(object sender, RoutedEventArgs e)
    {
        if (active is null) return;
        Checkpoint();
        if (sel is not null) Art.Cover(active, sel.Mm);
        else Art.AutoFit(active, Mons);
        Redraw();
        Store();
    }

    void Flip_Click(object sender, RoutedEventArgs e) => Transform("flip");
    void Rotate_Click(object sender, RoutedEventArgs e) => Transform("rot");

    void Transform(string op)
    {
        if (active is null) return;
        Checkpoint();
        Art.Turn(active, op);
        Redraw();
        Store();
    }

    void Split_Click(object sender, RoutedEventArgs e)
    {
        if (active is null) return;
        var pieces = Art.Split(active, Mons);
        if (pieces.Count == 1)
        {
            Status.Text = active.Angle != 0 ? "Set the angle back to 0° before splitting." : "The selected image doesn't cross a seam between monitors.";
            return;
        }
        Checkpoint();
        int i = layers.IndexOf(active);
        layers.RemoveAt(i);
        layers.InsertRange(i, pieces);
        active = pieces[^1];
        Redraw();
        Store();
        Status.Text = $"Split into {pieces.Count} pieces: drag each one to line it up.";
    }

    void FitView_Click(object sender, RoutedEventArgs e) => FitView();

    // ===== Angle and adjustments =====

    void SetAdj(string key, double value)
    {
        if (quiet) return;
        if (active is null) { quiet = true; SyncAdj(); quiet = false; return; }
        CheckpointBurst();
        Interact();
        if (key == "angle") Art.SetAngle(active, Math.Round(value), fast: true);   // only the preview turns now; the full image when it's drawn full size
        else active.Adj[key] = Math.Round(value);
        adjDirty = true;
        Redraw();
    }

    void ResetAdj_Click(object sender, RoutedEventArgs e)
    {
        if (active is null) return;
        Checkpoint();
        active.Adj = [];
        if (active.Angle != 0) Art.SetAngle(active, 0);
        Redraw();
        Store();
    }

    /// <summary>The sliders show the selected image's values.</summary>
    void SyncAdj()
    {
        bool was = quiet;
        quiet = true;
        AngleSlider.Value = active?.Angle ?? 0;
        BrightnessSlider.Value = active?.Adj.GetValueOrDefault("brightness") ?? 0;
        ContrastSlider.Value = active?.Adj.GetValueOrDefault("contrast") ?? 0;
        SaturationSlider.Value = active?.Adj.GetValueOrDefault("saturation") ?? 0;
        quiet = was;
    }

    // Smooth interaction: quick frames while something moves, full quality once it stops.
    void Interact()
    {
        fast = true;
        settleTimer.Stop();
        settleTimer.Start();   // wheel ticks and slider drags have no "release"
    }

    void Settle()
    {
        settleTimer.Stop();
        if (fast)
        {
            fast = false;
            foreach (var L in layers) if (L.Rough) Art.SetRotation(L, L.Angle);
            Redraw();
        }
        if (adjDirty) { adjDirty = false; Store(); }
    }

    // ===== Undo / redo: snapshots of the layout =====

    Snap Snapshot() => new([.. layers], layers.Select(L => ((double[])L.Place.Clone(), L.Rot, L.Flip, L.Crop, L.Angle, new Dictionary<string, double>(L.Adj))).ToList(),
                           Mons.Select(m => (double[])m.Mm.Clone()).ToList());

    void Checkpoint(Snap? snap = null)
    {
        undo.Add(snap ?? Snapshot());
        if (undo.Count > 100) undo.RemoveAt(0);
        redo.Clear();
    }

    /// <summary>One undo step for a run of wheel ticks, arrow presses or slider moves.</summary>
    void CheckpointBurst()
    {
        if (DateTime.UtcNow - lastStep > TimeSpan.FromSeconds(0.8)) Checkpoint();
        lastStep = DateTime.UtcNow;
    }

    void Restore(Snap s)
    {
        layers = [.. s.Layers];
        for (int i = 0; i < s.Layers.Count; i++)
        {
            var L = s.Layers[i];
            var (place, rot, flip, crop, angle, adj) = s.States[i];
            if (L.Rot != rot || L.Flip != flip || !(L.Crop ?? []).SequenceEqual(crop ?? []) || L.Angle != angle) Art.SetXf(L, rot, flip, crop, angle);
            L.Place = (double[])place.Clone();
            L.Adj = new(adj);
        }
        for (int i = 0; i < Math.Min(Mons.Count, s.Mms.Count); i++) s.Mms[i].CopyTo(Mons[i].Mm, 0);
        if (active is null || !layers.Contains(active)) active = layers.LastOrDefault();
        Redraw();
        Store();
    }

    void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    void Redo_Click(object sender, RoutedEventArgs e) => Redo();

    void Undo()
    {
        if (undo.Count == 0) return;
        redo.Add(Snapshot());
        var s = undo[^1];
        undo.RemoveAt(undo.Count - 1);
        Restore(s);
    }

    void Redo()
    {
        if (redo.Count == 0) return;
        undo.Add(Snapshot());
        var s = redo[^1];
        redo.RemoveAt(redo.Count - 1);
        Restore(s);
    }

    void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;   // the text boxes keep their own undo
        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.Control && e.Key == Key.Z) Undo();
        else if ((mods == ModifierKeys.Control && e.Key == Key.Y) || (mods == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Z)) Redo();
        else return;
        e.Handled = true;
    }

    // ===== Mouse and keyboard on the layout =====

    (double X, double Y) ToMm(Point p) => (view.X + p.X / view.K, view.Y + p.Y / view.K);

    bool Inside(Point p, double[] r)
    {
        var (x, y) = ToMm(p);
        return 0 <= x - r[0] && x - r[0] <= r[2] && 0 <= y - r[1] && y - r[1] <= r[3];
    }

    Rect BoxOf(double[] r)
    {
        var b = Art.Box(r, view);
        return new Rect(b[0], b[1], Math.Max(b[2] - b[0], 0), Math.Max(b[3] - b[1], 0));
    }

    /// <summary>The selected image's corners on the canvas: top-left, top-right, bottom-left, bottom-right.</summary>
    Point[] Corners()
    {
        var b = BoxOf(Art.LayerRect(active!));
        return [b.TopLeft, b.TopRight, b.BottomLeft, b.BottomRight];
    }

    int? HandleAt(Point p)
    {
        if (active is null) return null;
        var c = Corners();
        for (int i = 0; i < 4; i++) if (Math.Abs(c[i].X - p.X) <= 8 && Math.Abs(c[i].Y - p.Y) <= 8) return i;
        return null;
    }

    void StartDrag(Point p, double[]? target)
    {
        pan = null;
        resizeAnchor = null;
        drag = target is null ? null : (target, p, target[0], target[1]);
        pending = Snapshot();
        Board.Focus();
        Board.CaptureMouse();
        Redraw();
    }

    void StartPan(Point p)
    {
        drag = null;
        resizeAnchor = null;
        pending = null;
        pan = (p, view);
        Board.Focus();
        Board.CaptureMouse();
    }

    void Board_MouseDown(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(Board);
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2) { EditSize(p); return; }
        if (e.ChangedButton == MouseButton.Middle) StartPan(p);
        else if (e.ChangedButton == MouseButton.Right)
        {
            sel = Mons.LastOrDefault(m => Inside(p, m.Mm));
            StartDrag(p, Room ? null : sel?.Mm);   // the room's floor and walls stay where they are
        }
        else if (e.ChangedButton == MouseButton.Left)
        {
            if (HandleAt(p) is int i)   // corner: resize, anchored at the opposite corner
            {
                StartDrag(p, null);
                var r = Art.LayerRect(active!);
                (double, double)[] at = [(r[0], r[1]), (r[0] + r[2], r[1]), (r[0], r[1] + r[3]), (r[0] + r[2], r[1] + r[3])];
                resizeAnchor = at[3 - i];
                return;
            }
            var hit = layers.LastOrDefault(L => Inside(p, Art.LayerRect(L)));
            if (hit is not null)
            {
                active = hit;
                StartDrag(p, hit.Place);
            }
            else StartPan(p);
        }
        e.Handled = true;
    }

    void Board_MouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Board);
        mouseMm = ToMm(p);
        bool noSnap = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (pending is not null && (resizeAnchor is not null || drag is not null))
        {
            Checkpoint(pending);
            pending = null;
        }
        if (resizeAnchor is not null || drag is not null || pan is not null) Interact();
        if (resizeAnchor is var (ax, ay) && active is not null)   // the shape is kept; the corner follows whichever axis is dragged further
        {
            var (px, py) = ToMm(p);
            var (iw, ih) = active.Size;
            double s = Math.Max(Math.Max(Math.Abs(px - ax) / iw, Math.Abs(py - ay) / ih), 20.0 / iw);
            if (!noSnap) s = SnapScale(ax, ay, px, py, iw, ih, s);
            active.Place = [px >= ax ? ax : ax - iw * s, py >= ay ? ay : ay - ih * s, s];
            Redraw();
        }
        else if (drag is var (t, start, x0, y0))
        {
            t[0] = x0 + (p.X - start.X) / view.K;
            t[1] = y0 + (p.Y - start.Y) / view.K;
            if (!noSnap)
            {
                bool isMonitor = Mons.Any(m => m.Mm == t);
                var (dx, dy) = SnapRect(isMonitor ? t : Art.LayerRect(active!), t);
                t[0] += dx;
                t[1] += dy;
            }
            Redraw();
        }
        else if (pan is var (from, v))
        {
            view = (v.X - (p.X - from.X) / v.K, v.Y - (p.Y - from.Y) / v.K, v.K);
            Redraw();
        }
        else
        {
            if (Loupe.IsChecked == true) Redraw();
            Board.Cursor = HandleAt(p) is int i ? (i is 1 or 2 ? Cursors.SizeNESW : Cursors.SizeNWSE) : null;
        }
    }

    void Board_MouseUp(object sender, MouseButtonEventArgs e)
    {
        Board.ReleaseMouseCapture();
        guides.Clear();
        if (cur is not null && (drag is not null || resizeAnchor is not null) && pending is null) Store();   // keeps the thumbnail in step with the layout
        drag = null;
        resizeAnchor = null;
        pan = null;
        pending = null;
        Settle();
        Redraw();
    }

    void Board_MouseLeave(object sender, MouseEventArgs e)
    {
        if (Loupe.IsChecked == true && Mouse.Captured != Board) { mouseMm = null; Redraw(); }
    }

    void Board_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        int up = e.Delta > 0 ? 1 : -1;
        var p = e.GetPosition(Board);
        var (px, py) = ToMm(p);   // the point under the cursor stays put
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))   // zoom the selected image (Shift = fine)
        {
            var L = active;
            if (L is null) return;
            double f = Math.Pow(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 1.005 : 1.05, up);
            double ix = L.Place[0], iy = L.Place[1], s = L.Place[2];
            double wide = L.Size.W * s * f;
            if (!(50 < wide && wide < 50000)) return;   // mm; sane limits
            CheckpointBurst();
            L.Place = [px - (px - ix) * f, py - (py - iy) * f, s * f];
            adjDirty = true;   // stored once the wheel stops
        }
        else
        {
            double k = view.K * Math.Pow(1.15, up);
            if (!(fitK / 4 < k && k < fitK * 40)) return;
            view = (px - p.X / k, py - p.Y / k, k);
        }
        Interact();
        Redraw();
        e.Handled = true;
    }

    void Board_KeyDown(object sender, KeyEventArgs e)
    {
        (double, double)? d = e.Key switch { Key.Left => (-1, 0), Key.Right => (1, 0), Key.Up => (0, -1), Key.Down => (0, 1), _ => null };
        if (d is var (dx, dy))
        {
            if (sel is not null && !Room)
            {
                CheckpointBurst();
                sel.Mm[0] += dx;
                sel.Mm[1] += dy;
                adjDirty = true;
                Interact();
                Redraw();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Delete) { RemoveLayer(); e.Handled = true; }
    }

    void EditSize(Point p)
    {
        var m = Mons.FirstOrDefault(m => Inside(p, m.Mm));
        if (m is null || Room) return;
        var txt = Ask("Physical size", "Visible screen area in mm, width x height", $"{m.Mm[2]:0}x{m.Mm[3]:0}");
        var parts = txt?.ToLowerInvariant().Replace('×', 'x').Split('x');
        if (parts is not { Length: 2 } || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var mw)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var mh) || !(mw > 0 && mh > 0)) return;
        Checkpoint();
        m.Mm[2] = mw;
        m.Mm[3] = mh;
        Redraw();
        Store();
    }

    // Snapping: edges and centres of monitors (and of all of them together), with guides.

    List<HashSet<double>> SnapLines(double[]? exclude = null)
    {
        var rects = Mons.Where(m => m.Mm != exclude).Select(m => m.Mm).ToList();
        if (rects.Count > 0) rects.Add(Art.Union(rects));
        return [.. new[] { 0, 1 }.Select(a => rects.SelectMany(r => new[] { r[a], r[a] + r[a + 2] * 0.5, r[a] + r[a + 2] }).ToHashSet())];
    }

    /// <summary>Snap targets for <paramref name="v"/>: monitor guides, plus the nearest grid line if snapping to the grid.</summary>
    IEnumerable<double> Targets(IEnumerable<double> lines, double v) =>
        w.B.Grid.Snap ? lines.Append(Math.Round(v / Step) * Step) : lines;

    /// <summary>The shift that sticks the nearest edge or centre of <paramref name="rect"/> to a guide.</summary>
    (double Dx, double Dy) SnapRect(double[] rect, double[]? exclude)
    {
        double tol = 8 / view.K;
        var lines = SnapLines(exclude);
        guides.Clear();
        var outp = new double[2];
        for (int a = 0; a < 2; a++)
        {
            (double D, double T)? best = null;
            foreach (var v in new[] { rect[a], rect[a] + rect[a + 2] * 0.5, rect[a] + rect[a + 2] })
                foreach (var t in Targets(lines[a], v))
                    if (best is null || Math.Abs(t - v) < Math.Abs(best.Value.D)) best = (t - v, t);
            if (best is { } b && Math.Abs(b.D) < tol)
            {
                guides.Add((a, b.T));
                outp[a] = b.D;
            }
        }
        return (outp[0], outp[1]);
    }

    /// <summary>The scale at which the dragged corner lands on a guide (on the closer axis), else <paramref name="s"/>.</summary>
    double SnapScale(double ax, double ay, double px, double py, int iw, int ih, double s)
    {
        double tol = 8 / view.K;
        var lines = SnapLines();
        guides.Clear();
        (double D, int A, double T, double S)? best = null;
        foreach (var (a, anchor, sign, n) in new[] { (0, ax, px >= ax ? 1 : -1, iw), (1, ay, py >= ay ? 1 : -1, ih) })
        {
            double corner = anchor + sign * n * s;
            foreach (var t in Targets(lines[a], corner))
                if (Math.Abs(t - corner) < tol && sign * (t - anchor) > 0 && (best is null || Math.Abs(t - corner) < best.Value.D))
                    best = (Math.Abs(t - corner), a, t, sign * (t - anchor) / n);
        }
        if (best is not { } bs) return s;
        guides.Add((bs.A, bs.T));
        return bs.S;
    }

    // ===== Drawing =====

    void Board_SizeChanged(object sender, SizeChangedEventArgs e) => FitView();

    void FitView()
    {
        if (Board.ActualWidth < 2 || Mons.Count == 0) return;
        view = Art.FitView(Mons.Select(m => m.Mm), Board.ActualWidth, Board.ActualHeight);
        fitK = view.K;
        Redraw();
    }

    void Redraw() => Board.InvalidateVisual();   // WPF draws once per frame, with the latest positions

    static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0x1B, 0x1F, 0x24));
    static readonly Brush LabelBack = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
    static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80));
    static readonly Brush PinkBrush = new SolidColorBrush(Color.FromRgb(Art.Pink.R, Art.Pink.G, Art.Pink.B));
    static readonly Pen MonitorPen = new(new SolidColorBrush(Color.FromRgb(0x00, 0x68, 0xD9)), 2);
    static readonly Pen SelectedPen = new(new SolidColorBrush(Color.FromRgb(0xC7, 0x77, 0x00)), 3);
    static readonly Pen DropPen = new(new SolidColorBrush(Color.FromRgb(0x1A, 0x7F, 0x37)), 5);
    static readonly Pen CrossPen = new(new SolidColorBrush(Color.FromArgb(0x80, 0x00, 0x68, 0xD9)), 1) { DashStyle = new DashStyle([2, 6], 0) };
    static readonly Pen ActivePen = new(Ink, 1.5) { DashStyle = new DashStyle([4, 4], 0) };
    static readonly Pen ActiveHalo = new(Brushes.White, 3.5);
    static readonly Pen PiecePen = new(Muted, 1) { DashStyle = new DashStyle([2, 4], 0) };
    static readonly Pen GuidePen = new(PinkBrush, 1);
    static readonly Pen HandlePen = new(Ink, 1.5);
    static readonly Pen LoupeBorder = new(new SolidColorBrush(Color.FromArgb(0x33, 0, 0, 0)), 1);

    FormattedText Text(string s, double size, Brush brush, bool bold = false) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(FontFamily, FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    void Label(DrawingContext dc, FormattedText t, Point at, Brush back)
    {
        dc.DrawRoundedRectangle(back, null, new Rect(at.X - 8, at.Y - 4, t.Width + 16, t.Height + 8), 4, 4);
        dc.DrawText(t, at);
    }

    void Draw(DrawingContext dc)
    {
        double W = Board.ActualWidth, H = Board.ActualHeight;
        if (W < 2 || H < 2 || Mons.Count == 0) return;
        SyncAdj();
        var dpi = VisualTreeHelper.GetDpi(this);
        int pw = Math.Max((int)Math.Round(W * dpi.DpiScaleX), 1), ph = Math.Max((int)Math.Round(H * dpi.DpiScaleY), 1);
        // The picture is rebuilt only when something that shows in it changed; outlines, guides and handles are drawn over it.
        var key = new StringBuilder(FormattableString.Invariant($"{view}|{pw}x{ph}|{Step}|{Fill}|{fast}"));
        foreach (var L in layers)
            key.Append(FormattableString.Invariant(
                $"|{RuntimeHelpers(L)},{string.Join(",", L.Place)},{L.Angle},{L.Rough},{L.Rot},{L.Flip},{string.Join(",", L.Crop ?? [])},{string.Join(",", L.Adj.OrderBy(a => a.Key))},{L.Rotated?.Angle == L.Angle}"));
        foreach (var m in Mons) key.Append('|').Append(string.Join(",", m.Mm.Select(v => v.ToString(CultureInfo.InvariantCulture))));
        string k = key.ToString();
        if (k != frameKey || frame is null)
        {
            frameKey = k;
            var pv = (view.X, view.Y, view.K * pw / W);
            frame = Art.PreviewImage(layers, Mons, pv, pw, ph, step: Step, fill: Fill, fast: fast).ToBitmapSource();
        }
        dc.DrawImage(frame, new Rect(0, 0, W, H));
        if (layers.Any(L => L.Angle != 0 && L.Rotating == L.Angle && L.Rotated?.Angle != L.Angle) && !rotatingTimer.IsEnabled)
            rotatingTimer.Start();   // a background rotation is still running: look again shortly

        if (layers.Count > 1)   // every piece outlined faintly, so split pieces are easy to find
            foreach (var L in layers)
                if (L != active) dc.DrawRectangle(null, PiecePen, BoxOf(Art.LayerRect(L)));
        if (active is not null)
        {
            var r = BoxOf(Art.LayerRect(active));
            dc.DrawRectangle(null, ActiveHalo, r);
            dc.DrawRectangle(null, ActivePen, r);
        }
        foreach (var m in Mons)
        {
            var b = BoxOf(m.Mm);
            double cx = (b.Left + b.Right) / 2, cy = (b.Top + b.Bottom) / 2;   // centre cross
            dc.DrawLine(CrossPen, new Point(cx, b.Top), new Point(cx, b.Bottom));
            dc.DrawLine(CrossPen, new Point(b.Left, cy), new Point(b.Right, cy));
            if (m == hover) dc.DrawRectangle(null, DropPen, b);   // target of a drag from the list
            dc.DrawRectangle(null, m == sel ? SelectedPen : MonitorPen, b);
            var t = Text($"{m.Name}   {m.Px[2]} × {m.Px[3]} px" + (Room ? "" : $"   {m.Mm[2]:0} × {m.Mm[3]:0} mm"), 12, Ink);
            var at = new Point(b.Left + 14, b.Top + 12);
            Label(dc, t, at, LabelBack);
            double soft = Art.Softness(layers, m);
            if (soft > 1.3)   // the image has fewer pixels than this screen shows there
                Label(dc, Text($"Image enlarged {soft:0.0}× here: will look soft", 12, PinkBrush, bold: true), new Point(at.X, at.Y + t.Height + 10), LabelBack);
        }
        if (Room && w.B.DeskLabs is { } shape)
            foreach (var m in Mons)
                if (DeskLabs.Edge(shape, m) is var (at, says))
                {
                    double y = (m.Mm[1] + at - view.Y) * view.K, x = (m.Mm[0] + m.Mm[2] - view.X) * view.K;
                    dc.DrawLine(ActivePen, new Point((m.Mm[0] - view.X) * view.K, y), new Point(x, y));
                    var t = Text(says, 12, Ink);
                    Label(dc, t, new Point(x - t.Width - 14, y + 7), LabelBack);
                }
        if (layers.Count == 0)
        {
            var u = BoxOf(Art.Union(Mons.Select(m => m.Mm)));
            var t = Text(cur is null ? "Make a wallpaper (+ above the list), then drag an image onto a monitor" : Room ? "Drag an image from the list onto the floor or a wall, or beside them for the whole room" : "Drag an image from the list onto a monitor", 15, Muted);
            dc.DrawText(t, new Point((u.Left + u.Right - t.Width) / 2, Math.Min(u.Bottom + 22, H - t.Height - 8)));
        }
        foreach (var (a, v) in guides)
        {
            double p = (v - (a == 0 ? view.X : view.Y)) * view.K;
            dc.DrawLine(GuidePen, a == 0 ? new Point(p, 0) : new Point(0, p), a == 0 ? new Point(p, H) : new Point(W, p));
        }
        if (active is not null)   // resize handles, above the monitor outlines
            foreach (var c in Corners()) dc.DrawRectangle(Brushes.White, HandlePen, new Rect(c.X - 5, c.Y - 5, 10, 10));
        if (Loupe.IsChecked == true)
        {
            var u = Art.Union(Mons.Select(m => m.Mm));
            var got = Art.SeamLoupe(layers, Mons, Fill, mouseMm ?? (u[0] + u[2] / 2, u[1] + u[3] / 2));
            if (got is var (img, m1, m2))
            {
                double iw = img.W / dpi.DpiScaleX, ih = img.H / dpi.DpiScaleY;   // the loupe's pixels one for one
                double x = W - iw - 16, y = H - ih - 16;
                dc.DrawRoundedRectangle(Brushes.White, LoupeBorder, new Rect(x - 9, y - 30, iw + 17, ih + 38), 6, 6);
                var t = Text($"Seam {m1.Name} | {m2.Name}  ·  real pixels, gap closed", 12, Muted);
                dc.DrawText(t, new Point(x, y - 15 - t.Height / 2));
                dc.DrawImage(img.ToBitmapSource(), new Rect(x, y, iw, ih));
            }
        }
    }

    static int RuntimeHelpers(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);

    // ===== Dialogs =====

    /// <summary>A small text prompt; the trimmed text, "" if left empty, or null if cancelled.</summary>
    string? Ask(string title, string prompt, string initial = "")
    {
        var box = new TextBox { Text = initial, Width = 360, Margin = new Thickness(0, 8, 0, 0) };
        AutomationPropertiesName(box, prompt);
        var d = MakeDialog(title, prompt, box, "OK", "Cancel");
        d.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return d.ShowDialog() == true ? box.Text.Trim() : null;
    }

    static readonly string[] Swatches =
    [
        "#000000", "#1b1f24", "#3a3f47", "#6b7280", "#a3a9b3", "#d4d8de", "#f3f5f9", "#ffffff",
        "#0b1f3a", "#0068d9", "#3d8bfd", "#0f766e", "#1a7f37", "#65a30d", "#c77700", "#d97706",
        "#7f1d1d", "#d70015", "#d6248c", "#7c3aed", "#4c1d95", "#5b3a29", "#a16207", "#f5e6c8",
    ];

    static Color? ParseColor(string t) => Regex.IsMatch(t.Trim(), "^#[0-9a-fA-F]{6}$") ? (Color)ColorConverter.ConvertFromString(t.Trim()) : null;

    /// <summary>The colour behind the images: a palette and a #rrggbb box, in the app's own style. Null if cancelled.</summary>
    string? PickColor(string initial)
    {
        var hex = new TextBox { Text = initial, Width = 110, Margin = new Thickness(10, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        AutomationPropertiesName(hex, "Colour as #rrggbb");
        var sample = new Border { Width = 40, Height = 30, CornerRadius = new CornerRadius(6), BorderBrush = (Brush)FindResource("Hairline"), BorderThickness = new Thickness(1) };
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 8, Margin = new Thickness(0, 12, 0, 12) };
        foreach (var s in Swatches)
        {
            var b = new Button
            {
                Width = 34, Height = 28, Margin = new Thickness(2), Padding = new Thickness(0), MinWidth = 0, ToolTip = s,
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(s)), BorderBrush = (Brush)FindResource("Hairline"),
            };
            AutomationPropertiesName(b, s);
            b.Click += (_, _) => hex.Text = s;
            grid.Children.Add(b);
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(sample);
        row.Children.Add(hex);
        var body = new StackPanel();
        body.Children.Add(grid);
        body.Children.Add(row);
        var d = MakeDialog("Color behind images", "Pick a colour, or type one as #rrggbb.", body, "OK", "Cancel");
        void Show()
        {
            var c = ParseColor(hex.Text);
            sample.Background = c is { } v ? new SolidColorBrush(v) : Brushes.Transparent;
            ((Button)d.Tag).IsEnabled = c is not null;   // OK only for a real colour
        }
        hex.TextChanged += (_, _) => Show();
        Show();
        return d.ShowDialog() == true && ParseColor(hex.Text) is { } chosen ? $"#{chosen.R:x2}{chosen.G:x2}{chosen.B:x2}" : null;
    }

    static void AutomationPropertiesName(DependencyObject o, string name) => System.Windows.Automation.AutomationProperties.SetName(o, name);

    Window MakeDialog(string title, string prompt, UIElement body, string yes, string no) => MakeDialog(this, title, prompt, body, yes, no);

    internal static Window MakeDialog(Window? owner, string title, string prompt, UIElement body, string yes, string no)
    {
        var d = new Window
        {
            Title = title, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Owner = owner is { IsVisible: true } ? owner : null,
            WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"), FontSize = 13, Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF5, 0xF9)),
        };
        d.SourceInitialized += (_, _) => AppTitleBar(d);
        var ok = new Button { Content = yes, IsDefault = true, MinWidth = 88, Style = (Style)Application.Current.FindResource("AccentButtonStyle") };
        var cancel = new Button { Content = no, IsCancel = true, MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
        ok.Click += (_, _) => d.DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        var stack = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        stack.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        stack.Children.Add(body);
        stack.Children.Add(buttons);
        d.Content = stack;
        d.Tag = ok;
        return d;
    }

    static void FocusCancel(Window d) => ((StackPanel)d.Content).Children.OfType<StackPanel>().Last().Children.OfType<Button>().First(b => b.IsCancel).Focus();

    /// <summary>The title bar in the window's own light colour, not Windows' accent or dark one.</summary>
    static void AppTitleBar(Window d)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(d).Handle;
        int no = 0, ground = 0x00F9F5F3, ink = 0x00231D1A;   // BGR
        _ = DwmSetWindowAttribute(h, 20, ref no, 4);
        _ = DwmSetWindowAttribute(h, 35, ref ground, 4);   // Windows 11; ignored before
        _ = DwmSetWindowAttribute(h, 36, ref ink, 4);
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
}
