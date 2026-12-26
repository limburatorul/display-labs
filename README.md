# Display Labs

Two tools for Windows PCs with more than one monitor:

- **Windows put back.** A game in full screen that lowers the resolution makes Windows push every window
  around, often onto the other monitor. Display Labs remembers, every second, where each window is, and when
  the game ends and the resolution comes back it puts every window back: same monitor, same size, maximized
  or not. Its window shows what it remembered and what it did with each window.
- **Wallpapers that line up.** Wallpapers laid out in real millimetres, so a picture lines up across
  monitors of different sizes, resolutions and orientations, with a slideshow, "show when" rules, a slow
  drift, pictures of the day and Ctrl+Alt+← / → to switch. This was Spanwyse, its own app until 1.3; since
  Display Labs 1.1 it is part of Display Labs (`src/DisplayLabs/Wallpapers`), and Spanwyse's wallpapers and
  settings move over on the first start. Spanwyse's Python source is in this repository's history.

- **Wallpapers for Desk Labs.** When Desk Labs, the 3D desktop, is installed, the box button above the list makes a
  wallpaper for its room: the floor and the three walls are laid out unfolded, at the measures Desk Labs gives for this
  screen, and **Apply to Desk Labs** cuts the two pictures it needs and shows them there. The slideshow, the rules and
  the drift are for the monitors' wallpapers only.

Free, MIT, Windows 10 and 11. No account and no telemetry. Over the network Display Labs only asks GitHub
whether there is a newer version, 3 seconds after start and every hour; untick *Check for updates* to stop
it. A new version is downloaded by itself, checked against the size and SHA-256 GitHub publishes, and then offered:
**Install and restart** checks the file again and runs it. It is never installed unasked. Pictures of the day, when a wallpaper asks for
them, come from Bing, Wallhaven or Wikimedia Commons.

## How the windows are put back

- While the displays are as they normally are, Display Labs reads every window that has a taskbar button:
  its normal rectangle, whether it is maximized or minimized, and where it actually is.
- Windows moves windows during the resolution change itself, before any program hears of it, so the
  positions to put back are the last ones read before the displays changed. Display Labs stops reading as
  soon as the monitors differ from the normal ones.
- When the displays are back to normal it waits two seconds for Windows to finish its own shuffling, puts
  each window back without bringing it to the front, and checks again a moment later.
- A program running as administrator can only be moved by a program running as administrator: Display Labs
  says when that kept a window from moving.
- It has to be running when the game starts: leave **Start with Windows** on.

## Files

| Path | Role |
|---|---|
| `src/DisplayLabs` | the app (C#, WPF, .NET 10); the wallpapers in `Wallpapers/` and `WallpapersWindow` |
| `tests/DisplayLabs.Check` | the wallpapers' arithmetic and the updater (`--quick`), then an end-to-end check that really drops the main display to 1920 × 1080 for a few seconds and checks the windows come back |
| `assets/make-icon.ps1` | draws `displaylabs.ico` |
| `packaging` | Inno Setup script and `build-release.ps1`, which runs the checks and builds the installer |

## Building

.NET 10 SDK, Python 3.11+ with `pip install pillow pyinstaller`, and Inno Setup 6.

```
dotnet run --project tests\DisplayLabs.Check
packaging\build-release.ps1
```

The installer lands in `publish\`.
