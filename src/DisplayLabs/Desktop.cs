using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DisplayLabs;

public enum Shape { Normal, Maximized, Minimized }

public enum Outcome { Moved, InPlace, Gone, Stuck }

[StructLayout(LayoutKind.Sequential)]
public record struct RECT(int Left, int Top, int Right, int Bottom)
{
    public readonly int Width => Right - Left;
    public readonly int Height => Bottom - Top;
}

[StructLayout(LayoutKind.Sequential)]
public record struct POINT(int X, int Y);

[StructLayout(LayoutKind.Sequential)]
public record struct WINDOWPLACEMENT(int Length, int Flags, int ShowCmd, POINT MinPosition, POINT MaxPosition, RECT NormalPosition);

/// <summary>One window as it was: its placement (restored rectangle and state) and where it actually was on screen.</summary>
public sealed record WindowSpot(IntPtr Handle, string Title, string App, Shape Shape, WINDOWPLACEMENT Placement, RECT Rect);

/// <summary>The monitors as Windows has them now, in real pixels. Two layouts are the same when every monitor has the same place and size.</summary>
public sealed record Layout(string Key, IReadOnlyList<(RECT Bounds, bool Main)> Monitors)
{
    public static Layout Now()
    {
        var found = new List<(RECT, bool)>();
        Desktop.EnumDisplayMonitors(0, 0, (h, _, _, _) =>
        {
            var info = new Desktop.MONITORINFO { Size = Marshal.SizeOf<Desktop.MONITORINFO>() };
            if (Desktop.GetMonitorInfo(h, ref info)) found.Add((info.Monitor, (info.Flags & 1) != 0));
            return true;
        }, 0);
        found = found.OrderBy(m => m.Item1.Left).ThenBy(m => m.Item1.Top).ToList();
        return new(string.Join(";", found.Select(m => $"{m.Item1.Left},{m.Item1.Top},{m.Item1.Right},{m.Item1.Bottom}{(m.Item2 ? "*" : "")}")), found);
    }

    public bool Equals(Layout? other) => other is not null && Key == other.Key;
    public override int GetHashCode() => Key.GetHashCode();

    public string Text => string.Join("   ·   ", Monitors.Select(m => $"{m.Bounds.Width} × {m.Bounds.Height}" + (m.Main ? " (main)" : "")));

    /// <summary>"main display", "display 2"…: the monitor a rectangle's centre is on.</summary>
    public string Where(RECT r)
    {
        int x = (r.Left + r.Right) / 2, y = (r.Top + r.Bottom) / 2;
        for (int i = 0; i < Monitors.Count; i++)
        {
            var b = Monitors[i].Bounds;
            if (x >= b.Left && x < b.Right && y >= b.Top && y < b.Bottom) return Monitors[i].Main ? "main display" : $"display {i + 1}";
        }
        return "off screen";
    }
}

/// <summary>Reading and putting back the windows that have a taskbar button.</summary>
public static class Desktop
{
    public static List<WindowSpot> Take()
    {
        var found = new List<WindowSpot>();
        EnumWindows((h, _) => { if (Read(h) is { } spot) found.Add(spot); return true; }, 0);
        return found;
    }

    /// <summary>The window as it is now; null when it is not one we keep (hidden, a tool window, a dialog, the desktop…).</summary>
    public static WindowSpot? Read(IntPtr h)
    {
        if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != 0) return null;
        if ((GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return null;
        // Cloaked: on another virtual desktop, or a suspended Store app's frame that is not really on screen.
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return null;
        int length = GetWindowTextLength(h);
        if (length == 0) return null;
        var cls = new StringBuilder(64);
        GetClassName(h, cls, cls.Capacity);
        if (cls.ToString() is "Progman" or "WorkerW") return null;   // the desktop itself

        var p = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(h, ref p) || !GetWindowRect(h, out RECT rect)) return null;
        var title = new StringBuilder(length + 1);
        GetWindowText(h, title, title.Capacity);
        var shape = IsIconic(h) ? Shape.Minimized : IsZoomed(h) ? Shape.Maximized : Shape.Normal;
        return new(h, title.ToString(), AppName(h), shape, p, rect);
    }

    static string AppName(IntPtr h)
    {
        GetWindowThreadProcessId(h, out uint pid);
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch (ArgumentException) { return ""; }   // it quit while we looked
    }

    public static bool InPlace(WindowSpot saved) => Read(saved.Handle) is { } now && Same(now, saved);

    static bool Same(WindowSpot a, WindowSpot b) =>
        a.Shape == b.Shape && a.Placement.NormalPosition == b.Placement.NormalPosition && (a.Shape == Shape.Minimized || a.Rect == b.Rect);

    /// <summary>Puts a window back where it was, without bringing it to the front.</summary>
    public static Outcome Put(WindowSpot saved)
    {
        IntPtr h = saved.Handle;
        // Closed, or hidden since (sent to its own tray icon): showing it again would be a surprise.
        if (!IsWindow(h) || !IsWindowVisible(h)) return Outcome.Gone;
        if (InPlace(saved)) return Outcome.InPlace;

        // Async: a window whose program hangs would otherwise hang us too.
        var p = saved.Placement with { Flags = saved.Placement.Flags | WPF_ASYNCWINDOWPLACEMENT };
        if (saved.Shape == Shape.Maximized)
        {
            // Back to its normal size on the right monitor first: maximizing alone keeps it maximized wherever Windows put it.
            p.ShowCmd = SW_SHOWNOACTIVATE;
            SetWindowPlacement(h, ref p);
            p.ShowCmd = SW_SHOWMAXIMIZED;
        }
        else p.ShowCmd = saved.Shape == Shape.Minimized ? SW_SHOWMINNOACTIVE : SW_SHOWNOACTIVATE;
        return SetWindowPlacement(h, ref p) ? Outcome.Moved : Outcome.Stuck;
    }

    // ===== Windows =====

    const int GW_OWNER = 4, GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, DWMWA_CLOAKED = 14;
    const int SW_SHOWMAXIMIZED = 3, SW_SHOWNOACTIVATE = 4, SW_SHOWMINNOACTIVE = 7, WPF_ASYNCWINDOWPLACEMENT = 4;

    delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
    internal delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr l);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MONITORINFO { public int Size; public RECT Monitor, Work; public int Flags; }

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, IntPtr l);
    [DllImport("user32.dll")] internal static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr l);
    [DllImport("user32.dll")] internal static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern long GetWindowLongPtr(IntPtr h, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder name, int max);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT rect);
    [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);
    [DllImport("user32.dll")] static extern bool SetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out int value, int size);
}
