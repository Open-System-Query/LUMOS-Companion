# LUMOS-Companion

Cross-platform desktop companion window for [LUMOS](https://github.com/Open-System-Query/lumos) over USB or local networks, with built-in **Mosaic** and **Aura** themes plus custom JSON theme import.

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)

<p>
  <img src="docs/media/companion-tour.gif" alt="LUMOS Companion desktop walkthrough" width="100%" />
</p>

---

## Overview

Connect a LUMOS handset over USB (or local network) to open its full widescreen desktop workspace in a GPU-accelerated HiDPI vector window (`LD02`), complete with mouse drag-and-drop, keyboard focus navigation, screen-reader announcements, shared clipboard (`Ctrl+C`/`Ctrl+X`/`Ctrl+V`), fullscreen mode (`F11`), and shared PIN lock security.

---

## Themes

Switch between **Mosaic**, **Aura**, and any custom `.json` themes right in the top-right theme bar.

<p>
  <img src="docs/media/companion-themes.png" alt="LUMOS Companion in Mosaic and Aura themes" width="100%" />
</p>

### Custom Theme JSON

Create a `.json` file (or reuse any LUMOS theme `.json` with an optional `"companion"` block):

```json
{
  "id": "midnight-glass",
  "name": "Midnight Glass",
  "baseStyle": "aura",
  "showTopBar": true,
  "topBarBadge": "Midnight Glass",
  "backdropColors": ["#0B1026", "#172554", "#1E1B4B"],
  "cardBackground": "#CC111827",
  "cardBottomColor": "#E60B1120",
  "cardBorder": "#4422D3EE",
  "accentColor": "#22D3EE",
  "buttonForeground": "#06131A",
  "cornerRadius": 10
}
```

Apply it in any of three ways:

1. **In the app:** Click **`+ Import JSON`** in the top-right theme bar and pick your `.json` file.
2. **Themes folder:** Place `.json` files in `%LOCALAPPDATA%\LUMOS-Companion\themes\` (Windows), `~/.local/share/LUMOS-Companion/themes/` (Linux), or `~/Library/Application Support/LUMOS-Companion/themes/` (macOS).
3. **Command line:** `LUMOS-Companion --theme midnight-glass` or `LUMOS-Companion --theme path/to/midnight-glass.json`.

---

## Controls

| Input | Action |
| --- | --- |
| **Top edge** | Expand status bar and quick actions |
| **Bottom edge** | Open running apps switcher |
| **Tap Super key** (`Ctrl+Space`) | Toggle Start / Home |
| **Hold Super key** | Toggle side-by-side split view |
| **Tab / Shift+Tab** | Step keyboard focus across controls |
| **Ctrl+C / Ctrl+X / Ctrl+V** | Shared text, image, and file clipboard |
| **F11** | Toggle fullscreen |
| **Ctrl+Shift+A** | Toggle forwarding phone audio to this PC |

---

## Build

```sh
dotnet build LUMOS-Companion.slnx -c Release
dotnet run --project Source/LUMOS.Companion/LUMOS.Companion.csproj -c Release
```

Optional CLI flags: `LUMOS-Companion --host <device-ip> --port 2326 --theme <id-or-json>`

## Related Repositories

- **[LUMOS](https://github.com/Open-System-Query/lumos):** Core mobile operating system.
- **[LUMUI](https://github.com/open-system-query/lumui):** General-purpose semantic UI framework.
- **[LUMOS-Design-Mosaic](https://github.com/Open-System-Query/lumos-design-mosaic)** & **[LUMOS-Design-Aura](https://github.com/Open-System-Query/lumos-design-aura):** Built-in design packs.

## License

GPL-3.0-only. See [LICENSE](LICENSE).
