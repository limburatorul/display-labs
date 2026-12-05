using System.Diagnostics;
using System.Runtime.InteropServices;
using DisplayLabs;
using Forms = System.Windows.Forms;

// End to end, the way a game does it: with Display Labs running, open two windows on the main display (one normal,
// in its bottom right corner, one maximized), drop the main display to 1920 × 1080 for a few seconds, put it back,
// and check both windows are where they started.
//
//   dotnet run --project tests\DisplayLabs.Check
//
// It really changes the resolution for about five seconds, like a game starting and quitting.

Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
Forms.Application.EnableVisualStyles();

string keeperExe = Path.Combine(AppContext.BaseDirectory, "DisplayLabs.exe");
if (Process.GetProcessesByName("DisplayLabs").Length == 0) Process.Start(keeperExe, "--tray");

var main = Layout.Now().Monitors.First(m => m.Main).Bounds;
var corner = new Forms.Form { Text = "Display Labs check: corner", StartPosition = Forms.FormStartPosition.Manual,
    Bounds = new(main.Right - 1100, main.Bottom - 700, 1000, 600) };
var big = new Forms.Form { Text = "Display Labs check: maximized", StartPosition = Forms.FormStartPosition.Manual,
    Bounds = new(main.Left + 100, main.Top + 100, 800, 600), WindowState = Forms.FormWindowState.Maximized };
int failures = 0;

corner.Shown += async (_, _) =>
{
    big.Show();
    await Task.Delay(3000);   // Display Labs reads the windows every second
    var before = new[] { Desktop.Read(corner.Handle)!, Desktop.Read(big.Handle)! };

    var mode = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>(), dmPelsWidth = 1920, dmPelsHeight = 1080, dmFields = DM_PELSWIDTH | DM_PELSHEIGHT };
    Check(ChangeDisplaySettingsEx(null, ref mode, 0, CDS_FULLSCREEN, 0) == 0, "the main display went to 1920 × 1080");
    await Task.Delay(4000);
    Check(!Desktop.InPlace(before[0]), "Windows moved the corner window (otherwise this check proves nothing)");

    ResetDisplaySettings(null, 0, 0, 0, 0);   // back to the registry's mode, as when a game quits
    await Task.Delay(8000);   // Display Labs: 2 s to settle, 2.5 s to put back and check
    foreach (var w in before) Check(Desktop.InPlace(w), $"\"{w.Title}\" is back: {Desktop.Read(w.Handle)?.Rect} (was {w.Rect}, {w.Shape})");

    big.Close();
    corner.Close();
};

Forms.Application.Run(corner);
Console.WriteLine(failures == 0 ? "All good." : $"{failures} failed.");
return failures == 0 ? 0 : 1;

void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {what}");
    if (!ok) failures++;
}

[DllImport("user32.dll", CharSet = CharSet.Unicode)]
static extern int ChangeDisplaySettingsEx(string? device, ref DEVMODE mode, IntPtr hwnd, int flags, IntPtr param);
[DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
static extern int ResetDisplaySettings(string? device, IntPtr mode, IntPtr hwnd, int flags, IntPtr param);

partial class Program
{
    const int CDS_FULLSCREEN = 4, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
struct DEVMODE
{
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
    public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
    public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
    public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
    public short dmLogPixels;
    public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
    public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
}
