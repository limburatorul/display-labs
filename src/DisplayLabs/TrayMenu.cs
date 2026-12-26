using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace DisplayLabs;

static class TrayMenu
{
    /// <summary>A menu in the studio's tray colours, following the Windows (taskbar) mode, read each time it opens.</summary>
    public static ContextMenu Create(bool? dark = null)
    {
        bool night = dark ?? Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is not 1;
        var m = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        m.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DisplayLabs;component/TrayMenu.xaml") });
        void Set(string key, string ifNight, string ifDay) => m.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(night ? ifNight : ifDay));
        Set("MenuBg", "#1B2029", "#F7F8FA");
        Set("MenuEdge", "#2C3440", "#D5DAE1");
        Set("MenuText", "#E8EEF6", "#1A1D23");
        Set("MenuHover", "#2E3747", "#E3E8EF");
        Set("MenuLine", "#2C3440", "#DDE2E8");
        Set("MenuHint", "#9AA5B5", "#5C6470");
        m.Style = (Style)m.Resources.MergedDictionaries[0][typeof(ContextMenu)];
        return m;
    }
}
