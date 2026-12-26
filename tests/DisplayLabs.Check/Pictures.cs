using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Text.RegularExpressions;
using DisplayLabs;
using System.IO;

/// <summary>The app's own pieces drawn off screen into PNGs: nothing is shown, no settings are read.</summary>
static class Pictures
{
    public static void Draw(string folder)
    {
        var t = new Thread(() =>
        {
            var app = new DisplayLabs.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            Directory.CreateDirectory(folder);
            var ground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF5, 0xF9));

            Save(Notice.Preview("Windows put back", "3 windows are back where they were.", "OK"), 392, "notice-restored", Brushes.LightSlateGray);
            Save(Notice.Preview("Display Labs is still watching", "It keeps your windows' places from here. Right-click the icon to exit.", "OK"), 392, "notice-tray", Brushes.LightSlateGray);

            var d = WallpapersWindow.MakeDialog(null, "Delete wallpaper", "Delete “Mountains”? The image files stay on disk.", new FrameworkElement(), "Delete", "Cancel");
            var body = (FrameworkElement)d.Content;
            d.Content = null;
            var card = new Border { Background = d.Background, Child = body };
            System.Windows.Documents.TextElement.SetFontSize(card, 13);
            Save(card, double.PositiveInfinity, "dialog-delete", ground);

            foreach (bool dark in new[] { true, false })
            {
                var m = TrayMenu.Create(dark);
                void Add(string text, bool on = false, string keys = "", bool bold = false) =>
                    m.Items.Add(new MenuItem { Header = text, IsChecked = on, InputGestureText = keys, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal });
                Add("Open Display Labs", bold: true);
                Add("Put windows back now");
                m.Items.Add(new Separator());
                Add("Wallpapers…");
                Add("Next wallpaper", keys: "Ctrl+Alt+→");
                Add("Slideshow", on: true);
                m.Items.Add(new Separator());
                Add("Install version 1.1.3");
                m.Items.Add(new Separator());
                Add("Exit");
                Save(m, double.PositiveInfinity, dark ? "tray-menu-dark" : "tray-menu-light", Brushes.Gray);
            }

            // the main window's own XAML, without its code (which would watch windows and read settings)
            string xaml = File.ReadAllText(Path.Combine(Source(), "MainWindow.xaml"));
            xaml = Regex.Replace(xaml, @"\s(x:Class|Icon|Closing|Click)=""[^""]*""", "");
            var window = (Window)XamlReader.Parse(xaml);
            var content = (FrameworkElement)window.Content;
            window.Content = null;
            ((Border)window.FindName("UpdateBar")).Visibility = Visibility.Visible;
            ((TextBlock)window.FindName("UpdateText")).Text = "Version 1.1.3 is ready";
            ((TextBlock)window.FindName("UpdateNotes")).Text = "Updates now download by themselves.";
            ((System.Windows.Documents.Hyperlink)window.FindName("FooterLink")).Inlines.Clear();
            ((System.Windows.Documents.Hyperlink)window.FindName("FooterLink")).Inlines.Add("install version 1.1.3");
            ((System.Windows.Documents.Run)window.FindName("VersionText")).Text = "Display Labs 1.1.2";
            var page = new Border { Background = ground, Child = content, Width = 664, Height = 780 };
            System.Windows.Documents.TextElement.SetFontSize(page, 13);
            Save(page, 664, "bar", ground);
            ((Border)window.FindName("UpdateBar")).Visibility = Visibility.Collapsed;   // after "Later": the footer link
            Save(page, 664, "bar-later", ground);
            app.Shutdown();

            void Save(FrameworkElement e, double width, string name, Brush behind)
            {
                e.Measure(new Size(width, double.PositiveInfinity));
                var size = e.DesiredSize;
                e.Arrange(new Rect(size));
                e.UpdateLayout();
                var sheet = new DrawingVisual();
                using (var dc = sheet.RenderOpen())
                {
                    dc.DrawRectangle(behind, null, new Rect(0, 0, size.Width, size.Height));
                    dc.DrawRectangle(new VisualBrush(e) { Stretch = Stretch.None }, null, new Rect(size));
                }
                var picture = new RenderTargetBitmap((int)(size.Width * 1.5), (int)(size.Height * 1.5), 144, 144, PixelFormats.Pbgra32);
                picture.Render(sheet);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(picture));
                using var file = File.Create(Path.Combine(folder, name + ".png"));
                png.Save(file);
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
    }

    static string Source()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "src", "DisplayLabs"))) return Path.Combine(d.FullName, "src", "DisplayLabs");
        throw new DirectoryNotFoundException("src/DisplayLabs");
    }
}
