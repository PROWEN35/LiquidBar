# Making LiquidBar widgets

A widget pack is a folder:

```
my-widget/
  widget.json
  index.html
  (any css, js, images, fonts)
```

Zip the folder (or its contents) and install it from **Settings → Widgets → Install from .zip**. Installed packs live in `%LOCALAPPDATA%\LiquidBar\widgets\<id>`, so you can also drop a folder there and restart LiquidBar while developing.

## widget.json

```json
{
  "id": "my-widget",
  "name": "My Widget",
  "version": "1.0.0",
  "author": "You",
  "description": "One line shown in Settings.",
  "entry": "index.html",
  "width": 300,
  "height": 160,
  "permissions": ["system"]
}
```

| Field | Notes |
|---|---|
| `id` | Required. Lowercase letters, numbers, `.`, `_`, `-`. Max 64 chars. Installing a pack with an existing id replaces it. |
| `entry` | HTML file to load, relative to the pack folder. |
| `width`, `height` | Window size in pixels (60–1600 by 40–1200). The window is transparent, so leave a few pixels of margin for shadows. |
| `permissions` | `"system"`: live CPU, memory, disk, network and battery stats. `"processes"`: top processes by CPU, host name and OS. `"media"`: now-playing info and play/pause/next/previous. `"location"`: `LiquidBar.locate()` (Windows location). `"audio"`: live output level. |

## The page

The window has no background. Whatever you paint is what shows on the desktop. The bundled packs use `glass.css` for the liquid glass card; copy it if you want the same look.

- **Dragging:** pressing anywhere that isn't an `input`, `textarea`, `select`, `button`, `a`, `label` or `[contenteditable]` drags the widget. Add `data-no-drag` to any other element that needs its own clicks.
- **Right-click** opens the LiquidBar widget menu (keep on top, lock position, reload, hide).
- **Storage:** use `localStorage`. Each widget has its own origin, so keys never clash.
- **Network:** `fetch` works for APIs that allow CORS. Page navigation is locked to the widget's own files.

## JavaScript API

LiquidBar injects `window.LiquidBar` before your scripts run.

```js
LiquidBar.widgetId;                 // "my-widget"
LiquidBar.on('system', s => {       // needs "system" permission; fires every 1.5 s
  s.cpu;                            // percent
  s.memUsed; s.memTotal; s.memPercent;
  s.disk.freeGb; s.disk.totalGb;    // system drive
  s.net.downBps; s.net.upBps;
  s.battery.present; s.battery.percent; s.battery.charging;
  s.uptimeSec;
});
LiquidBar.on('processes', p => {    // needs "processes"; every 3 s
  p.host; p.os; p.total;
  p.top;                            // [{ name, cpu, memMb, count }]
});
LiquidBar.on('media', m => {        // needs "media"; every 1.5 s
  m.active; m.title; m.artist; m.album; m.playing;
  m.position; m.duration;           // seconds
  m.canNext; m.canPrevious;
  m.thumbnail;                      // data: URL or null
});
LiquidBar.media('playpause');       // also 'next', 'previous'
LiquidBar.openUrl('https://example.com'); // opens in the default browser (http/https only)
LiquidBar.resize(320, 200);               // change the window size
LiquidBar.menu();                          // open the widget menu
LiquidBar.on('audio', a => {               // needs "audio"; output peaks ~30 times a second
  a.l; a.r;                                 // 0..1
});
LiquidBar.locate();                        // needs "location"; answers with a 'location' message
LiquidBar.on('location', l => {            // { ok, lat, lon } or { ok: false, error }
});
```

Every widget also gets `html[data-material]` (`glass`, `chrome` or `cloud`, the Material setting, updated live) and the CSS variable `--lb-accent`: the taskbar tint, lifted so it reads on dark glass. It updates live when the tint changes, so `color: var(--lb-accent, #9cc3ff)` keeps a widget matched to the bar.

## Debugging

Set the environment variable `LIQUIDBAR_DEVTOOLS=1` before starting LiquidBar, then press F12 inside a widget to open DevTools.
