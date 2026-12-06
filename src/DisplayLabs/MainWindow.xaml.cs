using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DisplayLabs;

public sealed record Row(string Title, string Where, string Status, Brush? StatusBrush);

public partial class MainWindow : Window
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "Display Labs";

    readonly Keeper keeper = new();
    readonly Settings settings = Settings.Load();
    readonly System.Windows.Forms.NotifyIcon tray;
    readonly List<string> log = [];
    // The app lives in the tray for days: a check soon after start, then every hour, as the other Protagonist Labs apps do.
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(1) };
    Updater.Release? available;
    Version? dismissed;
    readonly Wallpapers wallpapers;
    WallpapersWindow? wallpapersWindow;
    bool exiting, toldAboutTray;

    public MainWindow()
    {
        InitializeComponent();
        StartWithWindows.IsChecked = Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue(RunName) is not null;

        tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "Display Labs",
            Visible = true,
        };
        tray.MouseClick += (_, e) =>
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left) ShowFromTray();
            else if (e.Button == System.Windows.Forms.MouseButtons.Right) ShowTrayMenu();
        };

        keeper.Changed += Refresh;
        keeper.Logged += Log;
        keeper.Restored += summary => { if (!IsVisible) tray.ShowBalloonTip(5000, "Display Labs", summary, System.Windows.Forms.ToolTipIcon.Info); };
        keeper.Start();
        Refresh();

        wallpapers = new Wallpapers();
        wallpapers.Attach(new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle());

        VersionText.Text = $"Display Labs {Updater.Current}";
        AutoUpdate.IsChecked = settings.CheckForUpdates;
        updateTimer.Tick += async (_, _) =>
        {
            updateTimer.Interval = TimeSpan.FromHours(1);
            if (settings.CheckForUpdates && available is null) await CheckForUpdates(manual: false);
        };
        updateTimer.Interval = TimeSpan.FromSeconds(3);
        updateTimer.Start();
    }

    // ===== Updates =====

    async Task CheckForUpdates(bool manual)
    {
        try { available = await Updater.Check(); }
        catch (Exception ex) when (Updater.Failed(ex))
        {
            // The automatic check stays quiet and tries again next hour; a click always answers.
            if (manual) Log("Couldn't check for updates: no connection, or GitHub is busy. Try again later.");
            return;
        }
        if (available is null || (!manual && available.Version == dismissed))
        {
            available = null;
            if (manual) Log($"Display Labs {Updater.Current} is the latest version.");
            return;
        }
        string what = available.Notes.Split('\n', 2)[0].Replace("**", "").Trim();
        Log($"Display Labs {available.Version} is available{(what.Length > 0 ? $": {what}" : ".")}");
        UpdateText.Text = $"Display Labs {available.Version} is available (you have {Updater.Current}).{(what.Length > 0 ? " " + what.TrimStart('#', ' ', '-', '*') : "")}";
        UpdateNow.IsEnabled = true;
        UpdateBar.Visibility = Visibility.Visible;
        if (!IsVisible) tray.ShowBalloonTip(5000, $"Display Labs {available.Version} is available", "Open Display Labs and click Update.", System.Windows.Forms.ToolTipIcon.Info);
    }

    async void CheckNow_Click(object sender, RoutedEventArgs e) => await CheckForUpdates(manual: true);

    void AutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        settings.CheckForUpdates = AutoUpdate.IsChecked == true;
        settings.Save();
    }

    // "Later" silences that version until Display Labs starts again.
    void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        dismissed = available?.Version;
        available = null;
        UpdateBar.Visibility = Visibility.Collapsed;
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (available is null) return;
        UpdateNow.IsEnabled = false;
        try
        {
            string installer = await Updater.Download(available, new Progress<double>(p => UpdateText.Text = $"Downloading Display Labs {available.Version}… {p:P0}"));
            UpdateText.Text = "Installing… Windows will ask for permission, then Display Labs starts again.";
            Log($"Installing Display Labs {available.Version}. Windows asks for permission; Display Labs starts again by itself.");
            Updater.Install(installer);   // Setup stops this copy and starts the new one
        }
        catch (Exception ex) when (Updater.Failed(ex) || ex is Win32Exception)
        {
            Log($"The update didn't download or start: {ex.Message}");
            UpdateText.Text = $"The update didn't download or start: {ex.Message}";
            UpdateNow.IsEnabled = true;
        }
    }

    void Refresh()
    {
        if (keeper.Restoring) Status("Accent", "Putting windows back…", "Moving each window to where it was before the displays changed.");
        else if (keeper.Away) Status("Amber", "The displays changed",
            $"Something (most likely a game in full screen) changed them. Display Labs is holding on to the positions from {keeper.TakenAt:HH:mm:ss} and puts the windows back when the displays return to normal.");
        else Status("Success", "Watching",
            $"{Count(keeper.Windows.Count)} remembered. If a game changes the resolution, they go back where they were when it ends.");

        NormalText.Text = keeper.Normal.Text;
        CurrentText.Text = keeper.Away ? keeper.Current.Text : "the same";
        UseCurrentButton.Visibility = keeper.Away ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.IsEnabled = !keeper.Away && !keeper.Restoring;
        WindowsHeader.Text = keeper.Away ? $"Windows remembered at {keeper.TakenAt:HH:mm:ss}" : "Windows remembered";
        WindowList.ItemsSource = keeper.Windows.Select(ToRow).ToList();
    }

    static string Count(int n) => n == 1 ? "1 window" : $"{n} windows";

    void Status(string brush, string title, string detail)
    {
        StatusDot.Fill = (Brush)FindResource(brush);
        StatusTitle.Text = title;
        StatusDetail.Text = detail;
        tray.Text = $"Display Labs: {title.TrimEnd('…')}";
    }

    Row ToRow(WindowSpot w)
    {
        var r = w.Rect;
        string where = w.Shape switch
        {
            Shape.Maximized => $"maximized on the {keeper.Normal.Where(r)}",
            Shape.Minimized => "minimized",
            _ => $"{r.Width} × {r.Height} at {r.Left}, {r.Top}, {keeper.Normal.Where(r)}",
        };
        if (w.App.Length > 0) where = $"{w.App}  ·  {where}";
        return keeper.LastOutcome.TryGetValue(w.Handle, out var o) ? o switch
        {
            Outcome.Moved => new(w.Title, where, "put back", (Brush)FindResource("Success")),
            Outcome.InPlace => new(w.Title, where, "was in place", (Brush)FindResource("Text2")),
            Outcome.Gone => new(w.Title, where, "closed or hidden", (Brush)FindResource("Text2")),
            _ => new(w.Title, where, "couldn't move", (Brush)FindResource("Danger")),
        } : new(w.Title, where, "", null);
    }

    void Log(string text)
    {
        log.Insert(0, $"{DateTime.Now:HH:mm:ss}   {text}");
        if (log.Count > 200) log.RemoveAt(log.Count - 1);
        LogList.ItemsSource = null;
        LogList.ItemsSource = log;
    }

    async void Restore_Click(object sender, RoutedEventArgs e) => await keeper.Restore();

    void UseCurrent_Click(object sender, RoutedEventArgs e) => keeper.UseCurrentAsNormal();

    void Wallpapers_Click(object sender, RoutedEventArgs e) => OpenWallpapers();

    void OpenWallpapers()
    {
        if (wallpapersWindow is null)
        {
            wallpapersWindow = new WallpapersWindow(wallpapers);
            wallpapersWindow.Closed += (_, _) => wallpapersWindow = null;
            wallpapersWindow.Show();
        }
        if (wallpapersWindow.WindowState == WindowState.Minimized) wallpapersWindow.WindowState = WindowState.Normal;
        wallpapersWindow.Activate();
    }

    /// <summary>
    /// The notification area menu, in the app's own style (a WPF menu, not Windows' plain one), made fresh each time:
    /// the wallpaper part shows next / previous, the slideshow and the wallpapers to pick.
    /// </summary>
    void ShowTrayMenu()
    {
        var m = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        void Add(string header, Action does, string? keys = null, bool? check = null, bool bold = false)
        {
            var mi = new MenuItem { Header = header, InputGestureText = keys ?? "", IsChecked = check == true, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
            mi.Click += (_, _) => does();
            m.Items.Add(mi);
        }
        Add("Open Display Labs", ShowFromTray, bold: true);
        Add("Put windows back now", async () => { if (!keeper.Away && !keeper.Restoring) await keeper.Restore(); });
        m.Items.Add(new Separator());
        Add("Wallpapers…", OpenWallpapers);
        var B = wallpapers.B;
        if (B.Presets.Count > 0)
        {
            Add("Next wallpaper", async () => await wallpapers.Step(1), "Ctrl+Alt+→");
            Add("Previous wallpaper", async () => await wallpapers.Step(-1), "Ctrl+Alt+←");
            Add("Slideshow", () => { B.Rotate.On = !B.Rotate.On; wallpapers.Save(); wallpapers.Schedule(); }, check: B.Rotate.On);
            m.Items.Add(new Separator());
            for (int i = 0; i < B.Presets.Count; i++)
            {
                int n = i;
                Add(B.Presets[i].Name, async () => await wallpapers.Go(n), check: B.Presets[i].Id == B.Applied);
            }
        }
        m.Items.Add(new Separator());
        Add("Exit", () => { exiting = true; Close(); });
        // A menu that belongs to no window in front never closes when clicked away from: put ours in front first.
        SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle());
        m.IsOpen = true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

    void StartWithWindows_Click(object sender, RoutedEventArgs e)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (StartWithWindows.IsChecked == true) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray");
        else key.DeleteValue(RunName, throwOnMissingValue: false);
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // Closing the window leaves it watching from the tray; "Exit" in the tray menu really quits.
    void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!exiting)
        {
            e.Cancel = true;
            Hide();
            if (!toldAboutTray) tray.ShowBalloonTip(5000, "Display Labs is still watching", "It keeps your windows' places from here. Right-click the icon to exit.", System.Windows.Forms.ToolTipIcon.Info);
            toldAboutTray = true;
            return;
        }
        wallpapersWindow?.Close();
        wallpapers.Quit();
        tray.Dispose();   // otherwise its icon lingers in the notification area
        Application.Current.Shutdown();
    }
}
