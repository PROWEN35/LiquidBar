# LiquidBar

Glass taskbar styles, a music island and desktop widgets for Windows 10 and 11.

<img src="docs/images/settings.png" width="760" alt="LiquidBar settings">

## Features

- **Taskbar styles:** Liquid Glass (frosted acrylic with a specular edge, sheen and a glow that follows your cursor), Acrylic, Blur, Transparent, or the Windows default.
- **Shapes** (inspired by KDE Plasma's Panel Colorizer): Full width, Floating (rounded bar lifted off the screen edges), or Islands (the taskbar split into separate rounded sections around your app buttons and tray, with see-through, click-through gaps).
- **Outline** (inspired by Hyprland window borders): a thin tint outline or a slowly rotating gradient.
- **Music island:** while something plays, a glass player rises from the taskbar and settles into a thin light strip. Hover it for album art, seekable progress, playback controls and volume. Drag it away and it stretches off the taskbar into a floating mini player; drop it back near the taskbar and it docks again. The equalizer follows the real audio level.

  <img src="docs/images/music-island.png" width="420" alt="Music island expanded"> <img src="docs/images/music-island-pull.png" width="420" alt="Pulling the music island off the taskbar">
- **Tint:** any color, any strength.
- **Smart:** can go solid while a window is maximized, and the highlights hide during fullscreen apps.
- **Widgets:** install HTML widget packs from a `.zip`. Built in: Clock, System Monitor, Weather, Sticky Note, Calendar, Now Playing, Conky, plus ten code-art widgets rendered live on your GPU: ASCII Donut, a 3D Rose, a raymarched Mandelbulb, a ray-traced Black Hole, Liquid Chrome, Nebula, Terrain flyover, Lorenz Attractor, Galaxy and Code Rain. Several float straight on the desktop with no frame. Drag them anywhere; drop one next to another and the two merge into a single slab of glass.
  <img src="docs/images/code-art-widgets.png" width="760" alt="Code-art widgets">
- **Liquid islands:** when apps open or close, taskbar islands glide to their new size on springs, and islands that come close grow a liquid bridge that thins and snaps as they separate.
- **Match wallpaper:** tint the glass with your wallpaper's main color.
- Runs from the tray. Exiting puts your taskbar back exactly as it was.

## Install

Download `LiquidBar-Setup-x.y.z.exe` from [Releases](https://github.com/PROWEN35/LiquidBar/releases) and run it. No admin rights needed. A portable zip is there too.

The exe is not code-signed yet, so Windows SmartScreen will warn the first time. Click **More info → Run anyway**.

### Windows 11

Windows 11 draws a solid layer over the taskbar, which hides every glass effect. LiquidBar asks on first run whether to turn on its **Windows 11 taskbar helper**. The helper is a small DLL (`LiquidBarTAP.dll`) loaded into Explorer through the Windows XAML diagnostics API. It only fades the taskbar's background rectangle, and it restores it when you pick Normal or exit. Some antivirus tools flag this kind of loading. You can turn it off any time in Settings. Restarting Explorer unloads it completely.

## Widgets

A widget is a folder with a `widget.json` and an HTML page. Zip the folder and use **Settings → Widgets → Install from .zip**. See [docs/WIDGETS.md](docs/WIDGETS.md) for the format and the `LiquidBar` JavaScript API.

Widgets run in WebView2, each on its own isolated origin. They can't touch your files or other widgets, and they can't navigate away from their own page.

## Build from source

Requirements: .NET 8 SDK, Visual Studio 2022 Build Tools with the C++ workload, and optionally Inno Setup 6 for the installer.

```powershell
./build.ps1 -Version 1.0.0
```

Output lands in `dist/`. Pushing a `v*` tag runs the same build on GitHub Actions and attaches the installer, portable zip and widget packs to a release.

## Uninstall

Use **Settings → Apps → LiquidBar → Uninstall**. The uninstaller restores the taskbar first.

## License

MIT
