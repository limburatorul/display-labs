using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DisplayLabs;

/// <summary>What the wallpapers need from Windows: monitors in mm, the per-monitor wallpaper API, and the "show when" signals.</summary>
public static class WinBits
{
    // ===== Monitors =====

    /// <summary>Every monitor with its physical size from its EDID (rotated ones recognised), first placed as Windows lays them out.</summary>
    public static List<Mon> DetectMonitors()
    {
        var found = new List<(string Dev, int[] Px)>();
        EnumDisplayMonitors(0, 0, (h, _, _, _) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref mi)) found.Add((mi.szDevice, [mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Width, mi.rcMonitor.Height]));
            return true;
        }, 0);
        var mons = new List<Mon>();
        foreach (var (dev, px) in found)
        {
            var (id, mm) = Edid(dev);
            var size = mm ?? (px[2] * 25.4 / 96, px[3] * 25.4 / 96);   // no EDID: assume 96 dpi
            if ((px[2] > px[3]) != (size.W > size.H)) size = (size.H, size.W);   // turned to portrait
            mons.Add(new Mon { Id = id, Name = dev.TrimStart('\\', '.'), Px = px, Mm = [0, 0, size.W, size.H] });
        }
        // First physical position: the Windows layout, scaled by the main monitor's density.
        var main = mons.FirstOrDefault(m => m.Px[0] == 0 && m.Px[1] == 0) ?? mons[0];
        double k = main.Mm[2] / main.Px[2];
        foreach (var m in mons) { m.Mm[0] = m.Px[0] * k; m.Mm[1] = m.Px[1] * k; }
        return mons;
    }

    /// <summary>(stable monitor id, its size in mm from the EDID or null).</summary>
    static (string Id, (double W, double H)? Mm) Edid(string dev)
    {
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        if (!EnumDisplayDevices(dev, 0, ref dd, 1)) return (dev, null);   // 1 = EDD_GET_DEVICE_INTERFACE_NAME
        var parts = dd.DeviceID.Split('#');   // \\?\DISPLAY#AOC3202#7&2db114b8&0&UID768#{guid}
        if (parts.Length < 3) return (dd.DeviceID, null);
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}\Device Parameters");
            if (key?.GetValue("EDID") is not byte[] { Length: >= 128 } e) return (dd.DeviceID, null);
            (double W, double H) mm = (e[66] | (e[68] >> 4) << 8, e[67] | (e[68] & 15) << 8);   // first detailed timing descriptor
            if (mm.W == 0 || mm.H == 0) mm = (e[21] * 10, e[22] * 10);   // some monitors only report centimetres
            return (dd.DeviceID, mm.W > 0 && mm.H > 0 ? mm : null);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return (dd.DeviceID, null); }
    }

    /// <summary>Identifies a display layout: which monitors, at which resolution and position (the same text Spanwyse used, so calibrations carry over).</summary>
    public static string Signature(IEnumerable<Mon> mons) =>
        string.Join("|", mons.Select(m => $"{m.Id}@[{string.Join(", ", m.Px)}]").OrderBy(s => s, StringComparer.Ordinal));

    // ===== Windows' per-monitor wallpaper API (IDesktopWallpaper) =====

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [return: MarshalAs(UnmanagedType.LPWStr)] string? GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetMonitorDevicePathAt(uint index);
        uint GetMonitorDevicePathCount();
        RECT GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorId);
        void SetBackgroundColor(uint color);
        uint GetBackgroundColor();
        void SetPosition(int position);
        int GetPosition();
    }

    [ComImport, Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
    class DesktopWallpaperCoClass { }

    /// <summary>
    /// Every monitor gets its own picture at its native resolution: Windows 11 ignores the old "Span" style once per-monitor
    /// wallpapers exist, and Fill at native size is 1:1. Calls throw COMException when Windows refuses.
    /// </summary>
    public sealed class Desk
    {
        const int Fill = 4;
        readonly IDesktopWallpaper api = (IDesktopWallpaper)new DesktopWallpaperCoClass();

        public List<string> Ids() => Enumerable.Range(0, (int)api.GetMonitorDevicePathCount()).Select(i => api.GetMonitorDevicePathAt((uint)i)).ToList();
        public string Get(string id) => api.GetWallpaper(id) ?? "";
        public void Set(string id, string path) => api.SetWallpaper(id, path);

        public (int Position, Dictionary<string, string> Paths) Snapshot() => (api.GetPosition(), Ids().ToDictionary(id => id, Get));

        public void Restore((int Position, Dictionary<string, string> Paths) snap)
        {
            api.SetPosition(snap.Position);
            var ids = Ids();
            foreach (var (id, path) in snap.Paths) if (path.Length > 0 && ids.Contains(id)) Set(id, path);
        }

        /// <summary>files: monitor id → picture at its native size. Returns the ids Windows doesn't know.</summary>
        public List<string> Show(IReadOnlyDictionary<string, string> files)
        {
            var known = Ids();
            api.SetPosition(Fill);
            foreach (var (id, path) in files) if (known.Contains(id)) Set(id, path);
            return files.Keys.Where(id => !known.Contains(id)).ToList();
        }
    }

    // ===== "Show when" =====

    /// <summary>Exe names (lower case) of everything running.</summary>
    public static HashSet<string> Processes()
    {
        var o = new HashSet<string>();
        foreach (var p in Process.GetProcesses())
            using (p) o.Add(p.ProcessName.ToLowerInvariant() + ".exe");
        return o;
    }

    public static bool WindowsDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
    }

    const string VdKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";

    /// <summary>
    /// ([(id, name)] in Windows' order, id of the one on screen). Explorer writes both to the registry once a second
    /// desktop has existed; with one desktop it may not have yet: then ([], null).
    /// </summary>
    public static (List<(string Id, string Name)> Desktops, string? Current) VirtualDesktops()
    {
        using var key = Registry.CurrentUser.OpenSubKey(VdKey);
        if (key?.GetValue("VirtualDesktopIDs") is not byte[] ids || key.GetValue("CurrentVirtualDesktop") is not byte[] cur) return ([], null);
        var o = new List<(string, string)>();
        for (int n = 0; n < ids.Length / 16; n++)
        {
            var g = new Guid(ids.AsSpan(n * 16, 16)).ToString();
            using var named = Registry.CurrentUser.OpenSubKey($@"{VdKey}\Desktops\{{{g.ToUpperInvariant()}}}");
            var name = named?.GetValue("Name") as string;
            o.Add((g, string.IsNullOrEmpty(name) ? $"Desktop {n + 1}" : name));   // never renamed: Windows calls it by its number
        }
        return (o, cur.Length == 16 ? new Guid(cur).ToString() : null);
    }

    /// <summary>Wallpaper Engine draws over the Windows wallpaper; its documented "-control stop" hides it. True if it was running.</summary>
    public static bool StopWallpaperEngine()
    {
        foreach (var name in new[] { "wallpaper64", "wallpaper32" })
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                    if (ProcessPath(p.Id) is { } path)
                    {
                        Process.Start(new ProcessStartInfo(path, "-control stop") { CreateNoWindow = true, UseShellExecute = false })?.Dispose();
                        return true;
                    }
        return false;
    }

    static string? ProcessPath(int pid)
    {
        IntPtr h = OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == 0) return null;
        try
        {
            var buf = new StringBuilder(1024);
            int size = buf.Capacity;
            return QueryFullProcessImageName(h, 0, buf, ref size) ? buf.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    // ===== Lock screen =====

    const string LockScript = """
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $ext = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 }
        $op = $ext | Where-Object { $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' }
        $act = $ext | Where-Object { $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' }
        [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime] | Out-Null
        [Windows.System.UserProfile.LockScreen, Windows.System.UserProfile, ContentType = WindowsRuntime] | Out-Null
        $get = $op.MakeGenericMethod([Windows.Storage.StorageFile]).Invoke($null, @([Windows.Storage.StorageFile]::GetFileFromPathAsync('{path}')))
        $get.Wait(-1) | Out-Null
        $act.Invoke($null, @([Windows.System.UserProfile.LockScreen]::SetImageFileAsync($get.Result))).Wait(-1) | Out-Null
        """;

    /// <summary>
    /// Windows' lock screen picture, through the LockScreen API that Windows PowerShell reaches (it would take the Windows
    /// SDK projection, 25 MB, to call it from here). True when Windows took it.
    /// </summary>
    public static async Task<bool> SetLockScreen(string path)
    {
        string script = LockScript.Replace("{path}", path.Replace("'", "''"));
        var psi = new ProcessStartInfo("powershell", $"-NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}")
        { CreateNoWindow = true, UseShellExecute = false };
        using var p = Process.Start(psi);
        if (p is null) return false;
        await p.WaitForExitAsync();
        return p.ExitCode == 0;
    }

    // ===== Smooth transitions =====

    /// <summary>
    /// One borderless window per monitor showing what it displays now, just above the desktop (under every app),
    /// click-through and never focused. Set the new wallpaper under it, then <see cref="FadeOut"/>. Empty when the desktop
    /// window can't be found.
    /// </summary>
    public static List<Window> FadeCover(IList<Mon> mons, IReadOnlyDictionary<string, string> shown)
    {
        IntPtr above = GetWindow(FindWindow("Progman", null), 3);   // GW_HWNDPREV: the window right above the desktop
        var wins = new List<Window>();
        if (above == 0) return wins;
        foreach (var m in mons)
        {
            if (!shown.TryGetValue(m.Id, out var file) || !File.Exists(file)) continue;
            BitmapImage img;
            try
            {
                img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;   // don't keep the file open: it may be deleted next
                img.UriSource = new Uri(file);
                img.EndInit();
                img.Freeze();
            }
            catch (Exception e) when (Pix.Unreadable(e)) { continue; }
            var w = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                ShowActivated = false, Background = Brushes.Black, Opacity = 0, Left = -32000, Top = -32000, Width = 10, Height = 10,
                Content = new Image { Source = img, Stretch = Stretch.UniformToFill },   // what Fill shows
            };
            w.SourceInitialized += (_, _) =>
            {
                var h = new WindowInteropHelper(w).Handle;
                SetWindowLongPtr(h, -20, GetWindowLongPtr(h, -20) | 0x08000000 | 0x80 | 0x20);   // NOACTIVATE | TOOLWINDOW | TRANSPARENT
                SetWindowPos(h, above, m.Px[0], m.Px[1], m.Px[2], m.Px[3], 0x10);   // SWP_NOACTIVATE, right below `above`
            };
            w.Show();
            w.Opacity = 1;
            wins.Add(w);
        }
        foreach (var w in wins) w.Dispatcher.Invoke(DispatcherPriority.Render, () => { });   // drawn before the wallpaper changes underneath
        return wins;
    }

    /// <summary>Gives Windows <paramref name="wait"/> ms to draw the new wallpaper, then fades the cover away.</summary>
    public static void FadeOut(List<Window> wins, int wait = 700, int duration = 900, int steps = 24)
    {
        if (wins.Count == 0) return;
        int i = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(wait) };
        t.Tick += (_, _) =>
        {
            t.Interval = TimeSpan.FromMilliseconds(duration / steps);
            i++;
            foreach (var w in wins)
                if (i > steps) w.Close();
                else w.Opacity = 1 - (double)i / steps;
            if (i > steps) t.Stop();
        };
        t.Start();
    }

    // ===== Windows =====

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public int dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr l);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string device, int index, ref DISPLAY_DEVICE dd, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string? title);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern long GetWindowLongPtr(IntPtr h, int index);
    [DllImport("user32.dll")] static extern long SetWindowLongPtr(IntPtr h, int index, long value);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, int flags);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
}
