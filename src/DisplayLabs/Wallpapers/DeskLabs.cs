using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace DisplayLabs;

/// <summary>The measures of Desk Labs's room, in its own units: what its card in %APPDATA%\ProtagonistLabs\apps says.</summary>
public sealed class RoomShape
{
    public int[] Screen { get; set; } = [];   // pixels
    public double Width { get; set; }         // the floor
    public double Depth { get; set; }         // the floor above the taskbar; its picture has the screen's shape and goes on under it
    public double Wall { get; set; }          // how high the walls' picture is
    public double Seen { get; set; }          // how much of the back wall is on the screen
}

/// <summary>
/// Wallpapers for Desk Labs, the 3D desktop: a room with a floor and three walls. The editor shows the room unfolded, as four
/// "monitors": the floor with the back wall above it and the side walls beside that, so a picture that crosses an edge here goes
/// on round the corner there. Out come the two pictures Desk Labs takes: the floor, and one strip for the walls.
/// </summary>
public static class DeskLabs
{
    const double Mm = 20;             // a unit of the room in the editor: the floor is then about as wide as a 32" screen
    const int WidestStrip = 8192;     // Desk Labs makes a wider one smaller

    public sealed record Card(string Exe, string[] Command, RoomShape Room);

    /// <summary>Desk Labs's card, or null when Desk Labs isn't here (or is one from before it had this). Another program wrote it, so everything is looked at.</summary>
    public static Card? Read(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            string exe = root.GetProperty("exe").GetString() ?? "";
            var command = root.GetProperty("commands").GetProperty("wallpaper").Deserialize<string[]>() ?? [];
            var room = root.GetProperty("room").Deserialize<RoomShape>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return Usable(room) && command.Contains("{floor}") && command.Contains("{walls}") && File.Exists(exe)
                   && Path.GetFileName(exe).Equals("DeskLabs.exe", StringComparison.OrdinalIgnoreCase) ? new(exe, command, room!) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    public static bool Usable(RoomShape? r) =>
        r is { Screen: [>= 320 and <= 16384, >= 320 and <= 16384], Width: >= 1 and <= 200, Depth: >= 1 and <= 200, Wall: >= 1 and <= 100, Seen: >= 0 and <= 100 };

    /// <summary>Floor, left wall, back wall, right wall. Zero is the middle of the edge where the back wall meets the floor, so a wallpaper stays put when the room changes a little.</summary>
    public static List<Mon> Surfaces(RoomShape r)
    {
        double w = r.Width * Mm, d = r.Depth * Mm, h = r.Wall * Mm;
        double k = r.Screen[0] / w, wk = Math.Min(k, WidestStrip / (w + 2 * d));   // pixels per mm
        int a = (int)Math.Round(d * wk), b = (int)Math.Round((d + w) * wk), end = (int)Math.Round((d + w + d) * wk), high = (int)Math.Round(h * wk);
        return
        [
            new() { Id = "floor", Name = "Floor", Px = [a, high, r.Screen[0], r.Screen[1]], Mm = [-w / 2, 0, w, w * r.Screen[1] / r.Screen[0]] },
            new() { Id = "left", Name = "Left wall", Px = [0, 0, a, high], Mm = [-w / 2 - d, -h, d, h] },
            new() { Id = "back", Name = "Back wall", Px = [a, 0, b - a, high], Mm = [-w / 2, -h, w, h] },
            new() { Id = "right", Name = "Right wall", Px = [b, 0, end - b, high], Mm = [w / 2, -h, d, h] },
        ];
    }

    /// <summary>Lines the editor draws across a surface, in mm from its top: what lies beyond them isn't seen in the room.</summary>
    public static (double At, string Says)? Edge(RoomShape r, Mon m) => m.Id switch
    {
        "floor" when r.Depth * Mm < m.Mm[3] - 1 => (r.Depth * Mm, "under the taskbar"),
        "back" when r.Seen > 0 && r.Seen < r.Wall => ((r.Wall - r.Seen) * Mm, "seen from here down"),
        _ => null,
    };

    /// <summary>The two pictures: each surface is cut on its own, at its own pixels, and the walls laid side by side.</summary>
    public static (Pix Floor, Pix Walls) Cut(IList<Layer> layers, IList<Mon> room, string fill)
    {
        var right = room[3];
        var walls = Pix.Solid(right.Px[0] + right.Px[2], right.Px[3], 0, 0, 0);
        foreach (var m in room.Skip(1)) walls.Paste(Art.MonitorImage(layers, m, fill), m.Px[0], 0);
        return (Art.MonitorImage(layers, room[0], fill), walls);
    }

    /// <summary>Tells Desk Labs to show them (it starts if it isn't running). Null, or what went wrong.</summary>
    public static string? Hand(Card card, string floor, string walls)
    {
        try
        {
            Process.Start(new ProcessStartInfo(card.Exe, card.Command.Select(c => c.Replace("{floor}", floor).Replace("{walls}", walls))))?.Dispose();
            return null;
        }
        catch (Win32Exception e) { return e.Message; }
    }
}
