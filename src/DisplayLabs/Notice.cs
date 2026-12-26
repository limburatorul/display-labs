using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DisplayLabs;

/// <summary>
/// Display Labs' own notifications, in its look instead of Windows' balloons: a card above the taskbar. It never takes
/// the focus, waits while a full-screen game or a presentation runs, stays while the pointer is on it and leaves after
/// 20 seconds. Clicking the card opens the same place the balloon did.
/// </summary>
public sealed class Notice : Window
{
    static readonly Queue<Notice> Waiting = new();
    static Notice? shown;
    static DispatcherTimer? retry;

    readonly TextBlock title;
    readonly string spoken;
    readonly DispatcherTimer life = new() { Interval = TimeSpan.FromSeconds(20) };

    public static void Post(string title, string body, string action, Action onAction, Action onOpen)
    {
        Waiting.Enqueue(new Notice(title, body, action, onAction, onOpen));
        Pump();
    }

    static void Pump()
    {
        if (shown is null && Waiting.Count > 0 && CanInterrupt()) Waiting.Dequeue().Appear();
        else if (shown is null && Waiting.Count > 0 && retry is null)
        {
            retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            retry.Tick += (_, _) => { retry!.Stop(); retry = null; Pump(); };
            retry.Start();
        }
    }

    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, [Out] int[] rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint nearest);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, [In, Out] int[] info);

    /// <summary>Not during a full-screen app, a presentation or quiet hours. Windows also says "busy" (2) with nothing full
    /// screen (26.12.2026: with only the desktop covering it), and then a notice would never come: that one
    /// counts only while the window in front covers its screen.</summary>
    private static bool CanInterrupt()
    {
        if (SHQueryUserNotificationState(out int state) != 0 || state == 5) return true;
        if (state is not (2 or 7)) return false;
        var front = GetForegroundWindow();
        GetWindowThreadProcessId(front, out uint owner);
        GetWindowThreadProcessId(GetShellWindow(), out uint shell);
        int[] window = new int[4], screen = new int[10];
        screen[0] = 40; // MONITORINFO: its size, the screen, the work area, flags
        return owner == shell || IsZoomed(front) || !GetWindowRect(front, window) || !GetMonitorInfo(MonitorFromWindow(front, 2), screen)
            || window[0] > screen[1] || window[1] > screen[2] || window[2] < screen[3] || window[3] < screen[4];
    }

    /// <summary>The card, never on screen: for the checks' pictures.</summary>
    internal static FrameworkElement Preview(string title, string body, string action)
    {
        var n = new Notice(title, body, action, () => { }, () => { });
        var card = (FrameworkElement)n.Content;
        n.Content = null;
        return card;
    }

    Notice(string heading, string body, string action, Action onAction, Action onOpen)
    {
        Title = heading;   // never drawn: the name assistive technology finds the window by
        spoken = $"{heading}. {body}";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 392;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;

        var card = new Border
        {
            Background = Brushes.White, BorderBrush = (Brush)Application.Current.FindResource("Hairline"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14), Margin = new Thickness(10), Cursor = Cursors.Hand,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.25 },
        };
        System.Windows.Documents.TextElement.SetForeground(card, new SolidColorBrush(Color.FromRgb(0x1A, 0x1D, 0x23)));

        var icon = new Image
        {
            Source = BitmapFrame.Create(new Uri("pack://application:,,,/DisplayLabs;component/displaylabs.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad),
            Width = 36, Height = 36, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 12, 0),
        };
        var close = new Button
        {
            Content = "\uE711", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, Padding = new Thickness(6),
            MinWidth = 0, Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Top,
        };
        AutomationProperties.SetName(close, "Close");
        close.Click += (_, _) => Leave();
        DockPanel.SetDock(close, Dock.Right);
        var top = new DockPanel();
        top.Children.Add(close);
        title = new TextBlock { Text = heading, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        top.Children.Add(title);

        var go = new Button { Content = action, Style = (Style)Application.Current.FindResource("AccentButtonStyle") };
        go.Click += (_, _) => { Leave(); onAction(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(go);

        var text = new StackPanel();
        text.Children.Add(top);
        text.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.FindResource("Text2"), Margin = new Thickness(0, 4, 0, 0) });
        text.Children.Add(buttons);
        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(text);
        card.Child = row;
        Content = card;

        Draggable(this, card, () => { Leave(); onOpen(); }, () => { });
        life.Tick += (_, _) => { if (!IsMouseOver && !card.IsMouseCaptured) Leave(); };
        MouseLeave += (_, _) => { life.Stop(); life.Start(); };
        SourceInitialized += (_, _) =>
        {
            // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW: never steals the focus, stays out of Alt+Tab
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000 | 0x80);
        };
    }

    /// <summary>Where a dragged card may be: the whole of it on the screen.</summary>
    internal static Point Inside(Point at, Size size, Rect screen) => new(
        Math.Max(screen.Left, Math.Min(at.X, screen.Right - size.Width)), Math.Max(screen.Top, Math.Min(at.Y, screen.Bottom - size.Height)));

    /// <summary>Moves with the mouse by its empty area or title; a press that didn't move it is a click.</summary>
    static void Draggable(Window window, UIElement surface, Action click, Action moved)
    {
        Point? from = null;
        Point origin = default;
        bool dragged = false;
        surface.MouseLeftButtonDown += (_, e) =>
        {
            from = window.PointToScreen(e.GetPosition(window));
            origin = new Point(window.Left, window.Top);
            dragged = false;
            surface.CaptureMouse();
        };
        surface.MouseMove += (_, e) =>
        {
            if (from is not { } start || !surface.IsMouseCaptured) return;
            var by = PresentationSource.FromVisual(window)!.CompositionTarget.TransformFromDevice.Transform(window.PointToScreen(e.GetPosition(window)) - start);
            if (!dragged && Math.Abs(by.X) < 4 && Math.Abs(by.Y) < 4) return;
            dragged = true;
            moved();
            var at = Inside(origin + by, new Size(window.ActualWidth, window.ActualHeight),
                new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight));
            (window.Left, window.Top) = (at.X, at.Y);
        };
        surface.MouseLeftButtonUp += (_, _) =>
        {
            if (from is null) return;
            from = null;
            surface.ReleaseMouseCapture();
            if (!dragged) click();
        };
    }

    void Appear()
    {
        shown = this;
        Left = -10000; Top = -10000;
        Show();
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 6;
        Top = area.Bottom - ActualHeight - 6;
        // a notice never takes the focus, so a screen reader would otherwise not know it came
        UIElementAutomationPeer.CreatePeerForElement(title)?.RaiseNotificationEvent(AutomationNotificationKind.Other,
            AutomationNotificationProcessing.ImportantMostRecent, spoken, "DisplayLabs.Notice");
        life.Start();
    }

    void Leave()
    {
        if (shown != this) return;
        life.Stop();
        shown = null;
        Close();
        Pump();
    }

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);
}
