using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO;
using DisplayLabs;
using Forms = System.Windows.Forms;

// End to end, the way a game does it: with Display Labs running, open two windows on the main display (one normal,
// in its bottom right corner, one maximized), drop the main display to 1920 × 1080 for a few seconds, put it back,
// and check both windows are where they started.
//
//   dotnet run --project tests\DisplayLabs.Check
//
// It really changes the resolution for about five seconds, like a game starting and quitting.
// First it checks how the updater reads GitHub's answer and downloads (from a server of its own on 127.0.0.1, into
// a folder of its own, running nothing); --quick stops there (what build-release.ps1 runs).
// --pictures <folder> draws the notices, a dialog, the tray menu and the update bar into PNGs, off screen.

int failures = 0;

// ===== Updater: which GitHub answers lead to running an installer =====
string Answer(string tag = "v1.4.0", string name = "DisplayLabs-v1.4.0-setup.exe", string? url = null,
              string digest = "sha256:65c670734aec88d42374b929e6b6007f93c8b0e298e7e85adb7caa5964e356d9") =>
    System.Text.Json.JsonSerializer.Serialize(new
    {
        tag_name = tag, body = "Windows put back faster\nmore",
        assets = new[] { new { name, size = 80_000_000, digest, browser_download_url = url ?? $"https://github.com/limburatorul/display-labs/releases/download/{tag}/{name}" } },
    });
bool Refused(string json) { try { Updater.Parse(json); return false; } catch (System.Text.Json.JsonException) { return true; } }

var good = Updater.Parse(Answer());
Check(good.Version == new Version(1, 4, 0) && good.Size == 80_000_000 && good.Sha256.Length == 64 && good.Notes.StartsWith("Windows put back"),
    "a normal release is read: version, size, SHA-256, notes");
Check(Refused(Answer(digest: "")), "no SHA-256 published: refused");
Check(Refused(Answer(digest: "sha1:" + new string('a', 40))), "a SHA-256 that isn't one: refused");
Check(Refused(Answer(url: "https://example.com/DisplayLabs-v1.4.0-setup.exe")), "an installer from anywhere but the repository's downloads: refused");
Check(Refused(Answer(name: "DisplayLabs-v1.4.0-setup.exe.bat")), "no installer among the assets: refused");
Check(Refused(Answer(tag: "latest")), "a tag that isn't a version: refused");
// ===== Updater: downloads by itself, keeps the file, never runs a changed one =====
{
    var payload = new byte[300_000];
    new Random(1).NextBytes(payload);
    bool broken = false, wrong = false;
    int served = 0;
    var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    server.Start();
    _ = Task.Run(async () =>
    {
        while (true)
        {
            using var c = await server.AcceptTcpClientAsync();
            var io = c.GetStream();
            var ask = new byte[4096];
            _ = await io.ReadAsync(ask);
            Interlocked.Increment(ref served);
            var body = wrong ? payload.Reverse().ToArray() : payload;
            var head = broken ? "HTTP/1.1 500 No\r\nContent-Length: 0\r\n" : $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n";
            await io.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head + "Connection: close\r\n\r\n"));
            if (!broken) await io.WriteAsync(body);
        }
    });
    Updater.Folder = Path.Combine(Path.GetTempPath(), "displaylabs-check-" + Environment.ProcessId);
    var ran = new List<string>();
    Updater.Launch = path => { ran.Add(path); return Task.CompletedTask; };   // as a declined UAC prompt: Setup ends, we're still here
    var next = new Updater.Release(new Version(9, 0, 0), "Better", $"http://127.0.0.1:{((System.Net.IPEndPoint)server.LocalEndpoint).Port}/setup",
        "DisplayLabs-v9.0.0-setup.exe", payload.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)));
    string file = Path.Combine(Updater.Folder, next.Name);
    async Task<bool> Fails(Func<Task> what) { try { await what(); return false; } catch (Exception e) when (Updater.Failed(e)) { return true; } }

    Directory.CreateDirectory(Updater.Folder);
    File.WriteAllText(Path.Combine(Updater.Folder, "DisplayLabs-v8.0.0-setup.exe"), "old");
    broken = true;
    Check(await Fails(() => Updater.Prepare(next)) && Updater.Waiting is null && !File.Exists(file), "updater: a failed download is silent: nothing waiting, nothing offered");
    broken = false;
    await Updater.Prepare(next);
    Check(Updater.Waiting == next && File.ReadAllBytes(file).SequenceEqual(payload) && Directory.GetFiles(Updater.Folder).Length == 1 && served == 2,
        "updater: the next check downloads it without a question; the older setup is gone");
    await Updater.Prepare(next);
    Check(served == 2, "updater: a second check doesn't download again");
    Updater.Restart();
    await Updater.Prepare(next);
    Check(served == 2 && Updater.Waiting == next, "updater: after a restart the file is reused");
    var screen = new System.Windows.Rect(0, 0, 1920, 1080);
    Check(Notice.Inside(new(-50, 2000), new(400, 100), screen) == new System.Windows.Point(0, 980), "notice: a dragged card stays on the screen");
    Updater.Dismiss(next);

    using (var held = await Updater.Ready(next))
        Check(Throws<IOException>(() => File.WriteAllText(file, "x")), "updater: the verified file can't be written while it is held to run");
    var tampered = (byte[])payload.Clone();
    tampered[5] ^= 1;
    File.WriteAllBytes(file, tampered);
    wrong = true;
    Check(await Fails(() => Updater.Install(next)) && ran.Count == 0 && !File.Exists(file) && Updater.Waiting is null,
        "updater: a file changed after the download is deleted and not run; a wrong checksum is deleted too");
    Updater.Restart();
    Check(await Fails(() => Updater.Prepare(next)) && Updater.Waiting is null && Directory.GetFiles(Updater.Folder).All(f => f.EndsWith(".part")),
        "updater: a download with the wrong checksum is not kept or offered");
    wrong = false;
    await Updater.Prepare(next);
    await Updater.Install(next);
    Check(ran.SequenceEqual([file]) && Updater.Waiting == next && File.Exists(file), "updater: Install runs the verified file; when Setup ends and we're still here it is still offered");
    File.WriteAllBytes(file, tampered);
    await Updater.Install(next);
    Check(ran.Count == 2 && File.ReadAllBytes(file).SequenceEqual(payload), "updater: a changed file is downloaded again before it runs");
    server.Stop();
    Directory.Delete(Updater.Folder, recursive: true);
}

if (Array.IndexOf(args, "--pictures") is >= 0 and var at && at + 1 < args.Length)
{
    Pictures.Draw(args[at + 1]);
    return failures == 0 ? 0 : 1;   // never on to the live check below: it changes the real resolution
}

// ===== Wallpapers: the arithmetic Spanwyse checked, moved here with it =====
Layer Img(Pix p, double[]? place = null, int[]? crop = null)
{
    var L = new Layer { Orig = p, Place = place ?? [0, 0, 1] };
    Art.SetXf(L, 0, false, crop);
    return L;
}
Pix White(int w, int h) => Pix.Solid(w, h, 255, 255, 255);
Mon M(string name, int[] px, double[] mm) => new() { Id = name, Name = name, Px = px, Mm = mm };

// A line at y = 250 mm lands at the same physical height on both monitors, whatever their density
// (31.5" 4K landscape beside a 27" 1440p portrait).
var src = White(2400, 1400);   // 1200 × 700 mm at 0.5 mm/px: covers both
for (int y = 499; y < 501; y++) for (int x = 0; x < 2400; x++) src[x, y] = (0, 0, 0, 255);
List<Mon> mons = [M("M0", [0, 0, 3840, 2160], [0, 0, 697, 392]), M("M1", [3840, 0, 1440, 2560], [697, 0, 336, 597])];
var line = Img(src, [0, 0, 0.5]);
var out1 = Art.Compose([line], mons);
Check(mons.All(m =>
{
    var dark = Enumerable.Range(0, m.Px[3]).Where(r => out1[m.Px[0] + 10, m.Px[1] + r].R < 128).ToList();
    return dark.Count > 0 && Math.Abs(dark.Average() - 250 / m.Mm[3] * m.Px[3]) < 2;
}), "wallpapers: a line meets at the same height on monitors of different density");
var red = Img(Pix.Solid(10, 10, 255, 0, 0), [697, 0, 60]);
var out2 = Art.Compose([line, red], mons);
Check(out2[10, 10] is (255, 255, 255, _) && out2[3850, 10] is (255, 0, 0, _), "wallpapers: a second image covers only its own monitor");

var pieces = Art.Split(line, mons);
Check(pieces.Count == 2 && pieces[0].Size.W + pieces[1].Size.W == 2400 && Art.Compose(pieces, mons).Data.SequenceEqual(out1.Data),
    "wallpapers: split at the seam, the pieces draw exactly like the whole");
List<Mon> stacked = [M("A", [0, 0, 3840, 2160], [0, 0, 697, 392]), M("B", [0, 2160, 2560, 1440], [50, 600, 597, 336]), M("C", [3840, 0, 1440, 2560], [697, 0, 336, 597])];
Check(Art.Seams(stacked, 1).SetEquals([496.0]) && Art.Seams(stacked, 0).SetEquals([697.0]), "wallpapers: seams of stacked monitors");
var huge = Img(White(2200, 1600), [0, 0, 0.5]);
var hugePieces = Art.Split(huge, stacked);
Check(hugePieces.Count == 4 && hugePieces.Select(p => p.Size).OrderBy(s => s).SequenceEqual([(806, 608), (806, 992), (1394, 608), (1394, 992)])
      && Art.Split(huge, stacked.Take(1).ToList()) is [var only] && only == huge, "wallpapers: split into four around stacked monitors");

var markPix = White(40, 20);
markPix[3, 2] = (255, 0, 0, 255);
bool turnsBack = new[] { new[] { "rot", "rot", "rot", "rot" }, ["flip", "flip"], ["rot", "flip", "rot", "flip"] }.All(ops =>
{
    var P = Img(markPix, crop: [2, 1, 30, 15]);
    foreach (var op in ops) Art.Turn(P, op);
    return Art.Source(P)[1, 1] == (255, 0, 0, 255);
});
var mark = Img(markPix, crop: [2, 1, 30, 15]);
Art.Turn(mark, "rot");
Check(turnsBack && mark.Size == (14, 28) && Art.Source(mark)[12, 1] == (255, 0, 0, 255), "wallpapers: turns and flips keep a crop on the same pixels");

List<Preset> timed = [new() { Time = "07:00" }, new(), new() { Time = "19:30" }];
Check((Art.PickByTime(timed, "12:00"), Art.PickByTime(timed, "20:00"), Art.PickByTime(timed, "05:00")) == (0, 2, 2) && Art.PickByTime([new Preset()], "12:00") == -1,
    "wallpapers: time of day picks the slot that started last, wrapping to yesterday's");

var grey = new Pix(2, 1, true);
grey[0, 0] = (100, 100, 100, 255);
var darker = grey.Adjusted(new Dictionary<string, double> { ["brightness"] = -50 });
Check(darker[0, 0] == (50, 50, 50, 255) && darker[1, 0].A == 0 && grey.Adjusted(new Dictionary<string, double> { ["brightness"] = 0 }) == grey,
    "wallpapers: adjustments change colour, never transparency");

Check(new[] { (333, 101), (144, 256) }.All(s => new[] { 1, 7.5, 33, 45, 90, -12, 179, 180 }.All(deg =>
      { var r = White(s.Item1, s.Item2).Rotated(deg, fast: true); return Art.RotatedSize(s.Item1, s.Item2, deg) == (r.W, r.H); })),
    "wallpapers: the size worked out for a tilted image is the one the rotation makes");
var tilt = Img(White(200, 100));
Art.SetAngle(tilt, 90);
Check(Art.Source(tilt) is { W: 100, H: 200 } && tilt.Size == (100, 200) && Art.LayerRect(tilt).Select(v => Math.Round(v)).SequenceEqual([50.0, -50, 100, 200])
      && Art.Split(tilt, mons) is [var t1] && t1 == tilt, "wallpapers: free rotation turns around the centre; tilted images aren't split");

List<Preset> rules = [new() { When = new() { Theme = "dark" } }, new(), new() { When = new() { App = "Game.exe" } }];
Check(Art.ContextMatch(rules, new HashSet<string> { "game.exe" }, true) == 2 && Art.ContextMatch(rules, new HashSet<string>(), true) == 0
      && Art.ContextMatch(rules, new HashSet<string>(), false) == -1, "wallpapers: a running app beats the theme rule");
List<Preset> vd = [new() { When = new() { Theme = "dark" } }, new() { When = new() { Desktop = "g2", Name = "Desktop 2" } }, new() { When = new() { App = "Game.exe" } }];
Check(Art.ContextMatch(vd, new HashSet<string>(), true, "g2") == 1 && Art.ContextMatch(vd, new HashSet<string>(), true, "g1") == 0
      && Art.ContextMatch(vd, new HashSet<string> { "game.exe" }, true, "g2") == 2, "wallpapers: the desktop rule sits between apps and the theme");

var tpl = Art.Template(mons);
double kk = 3840 / 697.0;
var back = Img(tpl, null!);
Art.AutoFit(back, mons);
Check(Math.Abs(tpl.W - 1033 * kk) < 1 && Math.Abs(tpl.H - 597 * kk) < 1 && back.Place.Zip(new[] { 0, 0, 1 / kk }).All(p => Math.Abs(p.First - p.Second) < 0.01),
    "wallpapers: the template, placed back, lands exactly on the layout");

List<Mon> wide = [M("L", [0, 0, 1920, 1080], [0, 0, 530, 300]), M("R", [1920, 0, 1920, 1080], [540, 0, 530, 300])];
var sq = Pix.Solid(1000, 1000, 128, 128, 128);
using (var gdi = new Pix.Gdi(sq))
using (var g = System.Drawing.Graphics.FromImage(gdi.Bitmap))
using (var font = new System.Drawing.Font("Segoe UI", 11, System.Drawing.GraphicsUnit.Pixel))
    g.DrawString(string.Concat(Enumerable.Repeat("detail ", 20)), font, System.Drawing.Brushes.White, 100, 50);
var top = Img(sq);
Art.AutoFit(top, wide);
var flat = Img(Pix.Solid(1000, 1000, 128, 128, 128));
Art.AutoFit(flat, wide);
Check(top.Place[0] == 0 && top.Place[2] == 1.07 && -top.Place[1] <= 50 * 1.07 && flat.Place.SequenceEqual([0, -385, 1.07]),
    "wallpapers: auto-fit covers everything and slides to the detail, else centres");
Check(Math.Round(Art.Softness([line], mons[0]), 2) == Math.Round(3840 / 697.0 * 0.5, 2) && Art.Softness([red], mons[0]) == 0, "wallpapers: softness per monitor");

var wideImg = Img(new Pix(2400, 1400, false));
Art.AutoFit(wideImg, mons);
var places = new HashSet<(double, double, double)>();
bool covered = true;
for (int t = 0; t < Art.DriftPeriod; t += Art.DriftStep)
{
    var r = Art.LayerRect(Art.Drift([wideImg], mons, t)[0]);
    covered &= mons.All(m => r[0] <= m.Mm[0] + 1e-6 && r[1] <= m.Mm[1] + 1e-6 && r[0] + r[2] >= m.Mm[0] + m.Mm[2] - 1e-6 && r[1] + r[3] >= m.Mm[1] + m.Mm[3] - 1e-6);
    places.Add((Math.Round(r[0], 1), Math.Round(r[1], 1), Math.Round(r[2])));
}
Check(Art.Drift([wideImg], mons, 0)[0].Place.SequenceEqual(wideImg.Place) && covered && places.Count > 10, "wallpapers: the drift moves and never bares a monitor's edge");

var loupe = Art.SeamLoupe([line], mons, "#000000", (697, 250));
Check(loupe is var (lp, a1, a2) && a1 == mons[0] && a2 == mons[1] && new[] { lp.W / 2 - 20, lp.W / 2 + 20 }
          .Select(x => Enumerable.Range(0, lp.H).Where(r => lp[x, r].R < 128).DefaultIfEmpty(-999).Average()).ToList() is [var l0, var l1]
      && l0 >= 0 && l1 >= 0 && Math.Abs(l0 - l1) < 4 && Art.SeamLoupe([line], mons.Take(1).ToList(), "#000000", (100, 100)) is null,
    "wallpapers: in the seam loupe the line meets");

// ===== Desk Labs's room =====
var shape = new RoomShape { Screen = [3840, 2160], Width = 37.2, Depth = 20, Wall = 12, Seen = 8.3 };
var room = DeskLabs.Surfaces(shape);
var (floorMon, leftMon, backMon, rightMon) = (room[0], room[1], room[2], room[3]);
Check(floorMon.Px[2] == 3840 && floorMon.Px[3] == 2160 && leftMon.Px[2] + backMon.Px[2] + rightMon.Px[2] is > 7900 and <= 8192
      && leftMon.Px[0] == 0 && backMon.Px[0] == leftMon.Px[2] && rightMon.Px[0] == backMon.Px[0] + backMon.Px[2] && leftMon.Mm[0] + leftMon.Mm[2] == backMon.Mm[0]
      && Math.Abs((rightMon.Px[0] + rightMon.Px[2]) / (double)rightMon.Px[3] - (37.2 + 40) / 12) < 0.01,
    "Desk Labs: the floor has the screen's pixels, the walls make one strip of the room's shape");
var slope = new Pix(1544, 658, false);   // brightness rises by one level every 8 px across and down: any jump at a corner shows
for (int yy = 0; yy < slope.H; yy++) for (int xx = 0; xx < slope.W; xx++) { byte v = (byte)((xx + yy) / 9); slope[xx, yy] = (v, v, v, 255); }
var all = Img(slope);
Art.AutoFit(all, room);
var (cutFloor, cutWalls) = DeskLabs.Cut([all], room, "#000000");
bool even = new[] { backMon.Px[0], rightMon.Px[0] }.All(x => Enumerable.Range(0, cutWalls.H).All(yy => Math.Abs(cutWalls[x - 1, yy].R - cutWalls[x, yy].R) <= 1));
even &= Enumerable.Range(0, 100).All(n => Math.Abs(cutFloor[n * 38, 0].R - cutWalls[backMon.Px[0] + (int)(n * 38 * (backMon.Px[2] / 3840.0)), cutWalls.H - 1].R) <= 1);
Check(even, "Desk Labs: a picture over the whole room goes on from wall to wall and from wall to floor");
Check(DeskLabs.Usable(shape) && !DeskLabs.Usable(null) && !DeskLabs.Usable(new()) && !DeskLabs.Usable(new() { Screen = [3840, 2160], Width = 1e9, Depth = 20, Wall = 12 })
      && !DeskLabs.Usable(new() { Screen = [3840], Width = 37, Depth = 20, Wall = 12 }), "Desk Labs: a card with impossible measures is refused");
string cardFile = Path.GetTempFileName(), exeFile = Path.Combine(Directory.CreateTempSubdirectory().FullName, "DeskLabs.exe");
string CardText(string exe, string measures = "\"screen\":[3840,2160],\"width\":37.2,\"depth\":20,\"wall\":12,\"seen\":8.3") =>
    $$"""{"exe":{{System.Text.Json.JsonSerializer.Serialize(exe)}},"commands":{"wallpaper":["--floor","{floor}","--walls","{walls}"]},"room":{ {{measures}} } }""";
DeskLabs.Card? CardOf(string text) { File.WriteAllText(cardFile, text); return DeskLabs.Read(cardFile); }
File.WriteAllText(exeFile, "");
Check(CardOf(CardText(exeFile)) is { Room.Width: 37.2, Command.Length: 4 }, "Desk Labs: its card is read");
Check(CardOf(CardText(exeFile + ".gone")) is null && CardOf(CardText(cardFile)) is null && CardOf(CardText(exeFile, "\"width\":\"x\"")) is null && CardOf("{}") is null && CardOf("[") is null
      && CardOf("[]") is null && CardOf("{\"exe\":3}") is null && DeskLabs.Read(cardFile + ".none") is null, "Desk Labs: no app, another program or a damaged card: refused");
File.Delete(cardFile);
Directory.Delete(Path.GetDirectoryName(exeFile)!, true);

if (args.Contains("--quick"))
{
    Console.WriteLine(failures == 0 ? "All good." : $"{failures} failed.");
    return failures == 0 ? 0 : 1;
}

// ===== Windows put back after a resolution change =====
Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
Forms.Application.EnableVisualStyles();

string keeperExe = Path.Combine(AppContext.BaseDirectory, "DisplayLabs.exe");
if (Process.GetProcessesByName("DisplayLabs").Length == 0) Process.Start(keeperExe, "--tray");

var main = Layout.Now().Monitors.First(m => m.Main).Bounds;
var corner = new Forms.Form { Text = "Display Labs check: corner", StartPosition = Forms.FormStartPosition.Manual,
    Bounds = new(main.Right - 1100, main.Bottom - 700, 1000, 600) };
var big = new Forms.Form { Text = "Display Labs check: maximized", StartPosition = Forms.FormStartPosition.Manual,
    Bounds = new(main.Left + 100, main.Top + 100, 800, 600), WindowState = Forms.FormWindowState.Maximized };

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

bool Throws<T>(Action act) where T : Exception { try { act(); return false; } catch (T) { return true; } }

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
