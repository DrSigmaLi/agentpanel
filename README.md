# Agent Panel

A status panel for a 1920×480 bar screen on Windows. It shows hardware sensors from
[LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor), the date and time,
your disks, and any numbers your own scripts publish, such as the usage quotas of coding agents
or another machine's load. It is drawn natively with [SkiaSharp](https://github.com/mono/SkiaSharp),
and its tray icon shows whether everything is running.

![Agent Panel: three pages on a 1920×480 bar screen switched by hotkeys, the same pages on a phone, and cards floating over any desktop as a click-through layer](docs/overview.png)

*Drawn by the panel itself from demo data: the names and numbers are invented. The wallpaper is the Wallpaper Engine
scene [cyberpunk edgerunners](https://steamcommunity.com/sharedfiles/filedetails/?id=2885492021) from the Steam
Workshop; Cyberpunk: Edgerunners and its characters belong to CD PROJEKT RED and Studio Trigger. Agent Panel's
licence does not cover it.*

- **Light.** Measured on one machine (2026-12-18, 30 s per page, the machine otherwise half busy): the
  whole panel, sensors and token-usage scanning included, costs about 17 % of one CPU core on the
  columns or agents page and 3 % on a corners page, and about 390–440 MB of memory. Fans are redrawn
  30 times a second, the rest of a full page 10 times a second, a corners page once a second; disk SMART
  data is read every 30 s, and disk activity comes from Windows' performance counters. The first
  token-usage scan of a large log history reads all of it once (67 GB in 145 s on that machine).
- **No build step.** Its C# files are compiled by PowerShell's `Add-Type` on first start and cached, so no
  .NET SDK is needed.
- **Laid out in JSON.** Columns, gauges, bars and the sensors behind them are set in one configuration file.
- **Looks after itself.** A tray controller keeps the renderer on the bar screen. The panel follows the
  screen when Windows rearranges displays, and hides when the screen is gone.
- **No bar screen needed.** [Desktop mode](#desktop-mode) puts small cards in the corners of any screen,
  and the [phone page](#phone-page) shows the pages on a phone or tablet.

## Requirements

- Windows 10 or 11, with a 1920×480 screen as part of the desktop. The panel finds the screen by its size.
  The font is Segoe UI Variable Display, which comes with Windows 11.
- [PowerShell 7](https://github.com/PowerShell/PowerShell) (tested with 7.6).
- Administrator rights once, to install. The data service then runs elevated at every sign-in: CPU and
  memory temperatures and disk SMART data need it.

## Install

In an elevated PowerShell 7, inside the cloned folder:

```powershell
./get_dependencies.ps1   # LibreHardwareMonitorLib, SkiaSharp and WebView2 from nuget.org
./install.ps1            # copies config.example.json to ~/.config/agentpanel/config.json if there is none,
                         # registers the two scheduled tasks and starts them
```

The panel appears within a few seconds. To fit it to your machine, edit `~/.config/agentpanel/config.json`
(see [Configuration](#configuration)), then choose **Restart renderer** in the tray menu. Changes to the
`port`, `paths`, `sensors`, `external` or `disks` settings take effect after **Restart data service**.

To find the sensor ids of your hardware, open <http://127.0.0.1:8830/api/sensors> while the service runs,
or:

```powershell
Invoke-RestMethod http://127.0.0.1:8830/api/sensors | Format-Table id, hardware, name, type, value
```

To remove the panel, run `./uninstall.ps1` (elevated). It stops the panel and removes the tasks; it deletes no files.

## Wallpaper Engine on the bar screen

A corners page shows the bar screen's own wallpaper. Wallpaper Engine keeps playing it while a full-screen
page covers it: its "pause while another application is maximized / fullscreen" does not count the panel,
and its command line pauses only all monitors at once. With a `wallpaper_engine` entry the panel instead
closes the wallpaper on that one monitor while a full-screen page shows, and opens it again for a corners
page, when the panel is paused or switched off, and if the renderer stops:

```json
"wallpaper_engine": { "exe": "…\\wallpaper_engine\\wallpaper64.exe", "monitor": 2, "playlist": "BarScreen" }
```

- `monitor` is Wallpaper Engine's monitor index, counted from 0 (`MonitorN` in its `config.json`).
- `playlist` is the name of a saved playlist, or give `file` (a wallpaper's `project.json` or media file).
  **The name must be ASCII**: the command line loses other characters, and an `openPlaylist` with a
  Chinese name opens nothing (exit code 5). The panel ignores a non-ASCII entry and logs why.
- Closing a wallpaper also frees its video memory; going back to a corners page takes a second or two
  while the playlist loads again.
- Nothing is sent while Wallpaper Engine is not running (a command would start it). If it restarts, it
  loads its saved wallpapers, and the panel closes the bar screen's one again within 30 s.
- Stopping the display task by hand (not from the tray) leaves the wallpaper closed until the next
  corners page.

## Settings page

A left click on the tray icon, or **Open settings** in its menu, opens the settings in a window of their own
(WebView2, which Windows 11 includes; `get_dependencies.ps1` fetches the three DLLs that host it). One window
at a time; it comes back at the size and place it was closed at. Without those DLLs the same page opens in
the default browser, at <http://127.0.0.1:8830/settings>. Pick a page in the tabs; the
preview shows it as the panel would draw it, from live data, including edits not yet applied. Click an
area of the preview to choose what it shows: a corner's kind (clock, quota rings, device rings, empty),
a column's kind, and the values in it, each with a picker of every value the data service has and its
current reading. **Apply to screen** saves the configuration (the previous file is kept as
`config.json.bak`); the panel restarts with it within a few seconds, and the tray reloads the pages and
hotkeys. The gear holds the language, the next-page hotkey, usage scanning and the recorded values.

The page writes only through the data service on `127.0.0.1`, and the service accepts a change only
with its own request header and from its own origin, so another web page in the browser cannot change
the configuration.

## Desktop mode

Small cards on an ordinary screen, the main one by default: each like a corner area of a `corners` page
(quota rings, device rings, a clock), on a dark rounded card, above other windows. Clicks pass through
them, and a card under the mouse fades almost out so what lies below can be read. They keep clear of the
taskbar, follow the screen's scaling (150 % draws them 1.5 times as large), and hide while a full-screen
window (a game, a video) is in front on that screen. A red dot on a card means the data is stale. Without
a bar screen only these cards are drawn.

Three arrangements (`arrange`):

| `arrange` | Where the cards go |
|---|---|
| `corners` | each in its `corner`; cards sharing a corner stack inward; a card without one takes the next free corner |
| `group` | all together at `group.at`, stacked `group.direction` (`vertical` or `horizontal`), in list order |
| `free` | each at its anchor `at` plus `x`, `y`: the distance in px from that anchor's edges (for a centre anchor, the shift from the centre) |

An anchor is a corner (`top_left` …), the middle of an edge (`top`, `left`, `right`, `bottom`) or `center`.
Positions are kept relative to an anchor, so they hold when the resolution changes.

The easiest way to set them is the **Desktop** tab of the [settings page](#settings-page): pick the screen
and an arrangement, then drag the cards on a scaled picture of that screen. In `corners` a card drops into
the nearest corner, in `group` the whole group moves to the nearest anchor, in `free` a card stays where it
is dropped and snaps to the edges. Switching to `free` keeps every card where it was. **Apply to desktop**
saves; the cards move within a few seconds.

```json
"desktop": {
  "enabled": true,
  "screen": "primary",
  "hotkey": "Ctrl+Alt+9",
  "arrange": "group",
  "group": { "at": "bottom_right", "direction": "vertical" },
  "cards": [
    { "type": "rings", "title": "Agents · 7-day left", "items": [ { "label": "Codex", "value": "ext:910", "unit": "%", "style": "quota" } ] },
    { "type": "rings", "title": "This PC", "items": [ { "label": "CPU", "value": "lhm:/amdcpu/0/load/0", "unit": "%" } ] },
    { "type": "clock" }
  ]
}
```

| Key | Default | |
|---|---|---|
| `screen` | `"primary"` | `"primary"`, a number (1 = the first screen Windows lists), or a device name such as `"\\\\.\\DISPLAY2"` |
| `cards` | — | `type` (`rings`, `clock`, `empty`), `title`, `items` as in a corner area (see [Pages](#pages)), plus `corner` or `at`, `x`, `y` |
| `areas`, `page` | — | the older form, still read when there are no `cards`: a `corners` page's `areas`, or those of the `corners` page `page` names, each card in its corner |
| `arrange` | `"corners"` | `corners`, `group` or `free` |
| `group` | `bottom_right`, `vertical` | `at` and `direction` for `group` |
| `hotkey` | none | hides and shows the cards for a while; which screen, or none, is chosen in the tray's **Display mode** |
| `hide_when_fullscreen` | `true` | |
| `backdrop` | `true` | `false`: no card, only the drop shadow (for a plain wallpaper) |
| `scale` | `0` | `0`: the screen's own scaling; else a factor such as `1.25` |
| `margin`, `gap` | `12`, `8` | distance from the screen's edges and between stacked cards, in px before scaling |

The top corners sit over the title bars of maximised windows, so the bottom corners are usually the
better choice.

## Phone page

No bar screen? Any phone or tablet on the same network can show the panel's pages in its browser,
laid out for its screen: the agent cards, the hardware columns and the corner rings, refreshed every
2 seconds. Swipe or tap the tabs to change page; tap the clock for full screen.

1. In the tray menu choose **Display mode → Phone or tablet…** (or the **Phone** tab of the settings) and turn
   it on. The data service saves `remote.enabled`, starts listening on `remote.port` (8831) and adds an inbound
   firewall rule, **Agent Panel phone page**: TCP on that port, Private network profile only, from the local
   subnet only. It runs elevated, so there is no UAC prompt. Turning it off closes both again.
2. Scan the QR code the tab shows with the phone's camera. It opens `http://<this PC>:8831/m#k=...`; the device
   keeps the access key, and the address alone works from then on. The tab warns when Windows calls the
   network Public (the port stays closed there).

`remote.pages` lists the page ids to show, in order; leave it empty for every enabled page. `install.ps1` adds
or removes the firewall rule to match `remote.enabled` as well.

What the device can reach: the page and its data (`/m/api/layout`, `/state`, `/series`), read-only.
Every data request must carry the access key, a random key made on first start and kept in
`remote_key.txt` in the log folder; delete that file and restart the service to replace it (every
device then needs the new link). The settings page, the configuration and every request that changes
something stay on `127.0.0.1`. The layout a device receives has only `language`, `columns` and the
chosen `pages`: no paths, task names or other settings. The traffic is plain HTTP, so anyone on the
same network can read the values in transit; keep it to a network you trust.

Keeping the screen on: browsers allow it only over HTTPS, so set the device's own auto-lock to never,
or show the page in a kiosk browser (for Android, e.g. FreeKiosk or Fully Kiosk Browser). `?refresh=5`
polls every 5 s; `?rotate=30` moves to the next page every 30 s; `?page=hardware` opens that page. The
page needs iOS 10.3 / Android Chrome 57 or later for its full layout; older browsers get a simpler one.

## Several devices

Coding agents are often used on more than one machine under one account. With sharing on, every device runs the data
service, one of them, the **hub**, merges what they send, and each panel shows the merged result: token usage
summed over the devices, the newest quota record of each account whichever device made it, and the hardware
readings of every device. Choose a machine that is always on as the hub. It needs no panel of its own:
`install.ps1 -ServiceOnly` registers the data service alone.

1. On the hub set `"share": { "role": "hub", "name": "Server" }` and run `install.ps1` (elevated). It adds the
   firewall rule **Agent Panel sharing** for `share.port`: Private networks only, from the local subnet and from
   Tailscale's addresses.
2. On every other device set `"share": { "role": "member", "name": "Desk", "hub": "http://<hub>:8832" }` and
   restart the data service. `hub` may be a list, tried in order.
3. Run `./share.ps1 -NewCode` on the hub and `./share.ps1 -Join <code>` on the member. A code works once, for
   ten minutes. `./share.ps1` alone shows who is connected; `-Remove <id>` on the hub ends a device's access.

| Key | Default | |
|---|---|---|
| `share.role` | `"off"` | `"off"`, `"member"` or `"hub"` |
| `share.device`, `share.name` | the computer's name | the id used in sources (lower-case letters, digits, `-`) and the name shown |
| `share.hub` | none | on a member: the hub's address, or several |
| `share.port`, `share.listen` | `8832`, `"+"` | on the hub: the port, and the address it listens on (`"+"`: all) |
| `share.accounts` | `{}` | `{ "codex": "work" }` when this device uses another account than the main one; its values are then `codex.work` |

Only numbers, names and times are sent: no credential, no text of a conversation, no path. A device can write only
its own data. The traffic is plain HTTP, the key included; between networks, or on one you do not trust, use the
hub's Tailscale address, which is encrypted. When the hub is away every device keeps showing its own data live and
the others' last totals; readings of a device not heard from for a minute disappear.

If the port is refused although nothing uses it, Windows has reserved it (Hyper-V and Docker do that, see
`netsh interface ipv4 show excludedportrange tcp`): choose one outside those ranges and outside the dynamic range.

## The tray icon

Windows 11 puts a new tray icon in the overflow area (the `^` button). To keep it on the taskbar, open
*Settings → Personalization → Taskbar → Other system tray icons*. The dot in the icon shows the state:

| Dot | Meaning |
|---|---|
| green | running |
| amber | the renderer is starting, or the data service is not elevated (no temperatures) |
| red | the data service has not answered for 5 s |
| grey | paused |

A left click opens the settings. The right-click menu, most used first:

```
● Running                          the state, in words
──────────────
Open settings
Page                     ▸         when there is more than one page; ticked: the one shown
Display mode             ▸         where the panel shows, below
Pause display
──────────────
Troubleshoot             ▸         Restart the panel · Restart the data service (admin) ·
                                   Save the current frame · Open the log folder
──────────────
Quit Agent Panel                   until the next sign-in
```

**Display mode** chooses where the panel shows; the three can be on together:

```
Full-screen panel     ● Screen 1 · 2560×1440   ○ Screen 2 · 1920×480   ○ … · main   ○ Off
Desktop cards         ○ Screen 1 · 2560×1440   ○ Screen 2 · 1920×480   ● … · main   ○ Off
Other devices         Phone or tablet…         opens the Phone tab of the settings: on/off and a QR code
```

The full-screen panel covers the screen it is given: a 1920×480 screen exactly, any other scaled to fit and
centred, black around it (`"panel": { "screen": n }`; `"auto"`, the default, takes the 1920×480 screen; `"off"`
none). The desktop cards go to the chosen screen (`desktop.screen`, `desktop.enabled`). A choice is saved in the
configuration and the panel follows within a few seconds.

**Language.** Everything the panel writes itself (the tray menu, the settings window, the panel and desktop
cards, the phone page) is in English or Chinese, dates included ("Friday · 18 Dec" / "周五 · 12月18日").
`"language"`: `"auto"` (the default) follows Windows' display language, and on a phone or tablet that
device's own; `"en"` or `"zh-CN"` fix it. A change, in the settings (gear → Language) or in the file, takes
effect at once: the menu is rebuilt and the panel restarts in a few seconds. Titles and labels you write in
the configuration are shown as written.

## Configuration

`~/.config/agentpanel/config.json` overrides the defaults below. Every script also takes `-Config <file>`.
A path starting with `~/` is under your home folder; a relative path is relative to the configuration file.

| Key | Default | Meaning |
|---|---|---|
| `port` | `8830` | the data service listens on `127.0.0.1:<port>` |
| `language` | `"auto"` | `"auto"` (Windows' display language), `"en"` or `"zh-CN"`: menu, settings, panel and phone page |
| `paths.lhm` | `~/.local/share/agentpanel/lhm` | LibreHardwareMonitor DLLs |
| `paths.skia` | `~/.local/share/agentpanel/skia` | SkiaSharp DLLs |
| `paths.build` | `~/.local/share/agentpanel/build` | compiled C# cache |
| `paths.logs` | `~/.config/agentpanel` | logs, `display.off` (pause), `preview.png` |
| `tasks.service`, `tasks.display` | `"Agent Panel service"`, `"Agent Panel display"` | scheduled task names |
| `sensors.skip_hardware` | `[]` | LibreHardwareMonitor hardware types never updated, e.g. `["GpuAmd"]` for a device whose driver misbehaves when polled |
| `sensors.storage_seconds` | `30` | how often disk SMART data (temperature, used space) is read |
| `external.registry_key` | `HKCU\SOFTWARE\HWiNFO64\VSB` | where external values are read |
| `external.value_prefix` | `ValueRaw` | external value `n` is the registry value `<prefix><n>` |
| `disks.min_size_gb` | `100` | smaller disks are not shown |
| `disks.labels` | `{}` | volume label → name shown, e.g. `{ "WD_BLACK_4TB": "Games" }` |
| `usage.enabled` | `false` | count token usage from the coding agents' local session logs; providers `claude`, `codex`, `antigravity`, for a chart's or footer's `usage` |
| `usage.codex` | `~/.codex/sessions` | Codex session logs (`token_count` events) |
| `usage.claude` | `["~/.claude/projects"]` | Claude Code project logs; several folders for several logins, counted as one provider |
| `usage.antigravity` | `~/.gemini/antigravity/conversations` | Antigravity's per-conversation SQLite databases, read through Windows' own `winsqlite3.dll`. Their format is not documented: the usage is read from each model response's step metadata, and an Antigravity update may change it |
| `usage.claude_sessions`, `usage.claude_accounts` | none | Claude per login. Claude Code's logs do not say which login made a call, but the Claude desktop app files each session under `<claude_sessions>\<account>\<organization>\local_*.json` (on Windows `~/AppData/Local/Claude-Data/<package>/claude-code-sessions`), and that file's `cliSessionId` is the log's `sessionId`. `claude_accounts`, `{ "<provider>": "<organization folder name>" }`, makes each such organization a provider of its own, still counted in `claude` too. Sessions not started from the desktop app count only in `claude` |
| `usage.days` | `31` | days of usage kept |
| `columns` | see the example | the layout, left to right |

### Values

Every number on the panel names its source:

- `"lhm:<id>"` is a LibreHardwareMonitor sensor, for example `"lhm:/amdcpu/0/temperature/2"` (see `/api/sensors`).
- `"ext:<n>"` is an external value, read from the registry every second.
- `"device:<id>/<reading>"` is a device's reading under a plain name: `cpu.load`, `cpu.temp`, `cpu.power`, `gpu.load`,
  `gpu.temp`, `gpu.power`, `gpu.mem`, `gpu.mem_used`, `gpu.mem_total` (GB), `ram.load`, `ram.used` (GB), `net.down`, `net.up`
  (Mbps), `net.down_pct`, `net.up_pct`, `disk.c.used`, `disk.c.read`, `disk.c.write` (%), `online` (1 or 0), `age` (s). Another
  device's external values are `ext.<n>`. See [Several devices](#several-devices).
- `"quota:codex/week.left"` is an account's quota: `week` or `five` (the 5-hour window), then `left`, `time` (time left in
  the window, %), `reset` (Unix s) or `hours` (to the reset). Codex's comes from its own logs, with `usage.enabled`.

### Columns

![The columns page of config.example.json](docs/screenshot.png)

*`config.example.json` drawn from `examples/demo_state.json`: `agentpanel_display.ps1 -Config config.example.json -State examples\demo_state.json -Png out.png`.*

There are three column types, each with a fixed width. Columns without an `x` are spread evenly across
the screen. Give `x` (in pixels) to place a column yourself.

**`rings`** (262 px) has a `title`, up to four `cells` (a 2×2 grid; `null` leaves a slot empty), and up to two `bars`.

```json
{ "type": "rings", "title": "Server", "offline": "ext:939",
  "cells": [ { "label": "CPU", "value": "ext:930", "unit": "%", "sub": { "source": "ext:938", "unit": "°C" } } ],
  "bars":  [ { "label": "C:", "used": "ext:960", "read": "ext:961", "write": "ext:962" } ] }
```

| Cell key | Meaning |
|---|---|
| `label`, `label_color` | name under the ring, and its colour (`"#6FA8FF"`) |
| `value`, `decimals`, `unit` | the number in the ring |
| `ring`, `min`, `max` | what fills the ring (default: `value`) and its range (default 0–100) |
| `inner` | a small word under the number, e.g. `"Mbps"` |
| `inner_ring` | a thin inner ring, 0–100 |
| `style` | `"quota"`: a red → amber → green ring, for a remaining quota |
| `sub` | the line under the label: a fixed text, or `{ "source", "decimals", "unit", "missing" }` |
| `sub_faint` | draw `sub` dimmer |

`offline` names a value; when that value is 0, the column title gets a red *offline*.

**`device`** (368 px) is a CPU or GPU card. It has a `title`, a `load` ring with the `temperature` in it,
and the `power` under it. It also has up to three `rows` (`label`, `source`, `unit`, `decimals`, `min`, `max`,
`divide`) and a graph of the `history` source, which defaults to `temperature`. For fans, give either
up to three small `fans` (`label`, `source` in RPM) or one `card_fan`: a graphics card whose fans turn
with that RPM.

**`clock_storage`** (298 px) shows the weekday, date and time, and below them one row per disk: used
space, temperature, and read and write activity.

### Pages

With a `pages` list the bar screen can show several pages, switched with global hotkeys or from the
tray menu's **Page** submenu. Without it there is one page: the columns.

```json
"next_page_hotkey": "Ctrl+Alt+0",
"pages": [
  { "id": "hardware",  "title": "Hardware",  "hotkey": "Ctrl+Alt+2", "layout": "columns" },
  { "id": "wallpaper", "title": "Wallpaper", "hotkey": "Ctrl+Alt+3", "layout": "corners",
    "areas": {
      "top_right":    { "type": "clock" },
      "bottom_left":  { "type": "rings", "title": "Agents", "items": [ { "label": "Claude", "value": "ext:940", "unit": "%", "style": "quota" } ] },
      "bottom_right": { "type": "rings", "title": "PC", "items": [ { "label": "CPU", "value": "lhm:/amdcpu/0/load/0", "unit": "%", "sub": "lhm:/amdcpu/0/temperature/2" } ] } } }
]
```

| Page key | Meaning |
|---|---|
| `id`, `title` | the page's name in `page.txt` and its name in the menu and on the screen |
| `hotkey` | a global hotkey that shows the page, e.g. `"Ctrl+Alt+2"` (modifiers `Ctrl`, `Alt`, `Shift`, `Win`) |
| `layout` | `"columns"`: the full-screen panel of `columns`. `"corners"`: the panel steps aside so the desktop wallpaper shows (for example a Wallpaper Engine wallpaper), and up to four small transparent areas sit in the screen's corners |
| `enabled` | `false` leaves the page out |
| `areas` | for `corners`: `top_left`, `top_right`, `bottom_left`, `bottom_right`, each `{ "type": "empty" }`, `{ "type": "clock" }` or `{ "type": "rings", "title", "items" }` with up to four rings (`label`, `value`, `unit`, `decimals`, `min`, `max`, `style: "quota"`, and `sub`: a temperature added to the label) |

**`"layout": "agents"`** shows coding agents' quotas the way [TokenMaster](https://github.com/DrSigmaLi/token-master)
does, plus a compact device column:

| Key | Meaning |
|---|---|
| `agents` | up to four cards: `name`, `org`, and sources `left7` (7-day quota left, %), `week_left` (time left in the week, %), `reset7` (Unix s), `left5`, `window5`, `reset5` (the same for a 5-hour window). Each window is a countdown bar: its length is the share of the quota **left**, coloured green (full) through amber to red (empty), with a white mark at the share of the window's time left. `extra`: `{ "label", "left", "reset", "hours" }` adds a third bar for a quota of its own, e.g. Claude's separate Fable limit (`hours`: its window, default 168). `chart`: `{ "series": "<source>", "usage": "<provider>", "usage_label" }` (provider `claude`, `codex` or `antigravity`) draws the last 24 h the way TokenMaster does, on one plot over a dotted grid: the `record`ed quota source in green on 0–100 % (broken where the quota was refilled), and the provider's token rate (a faint area) and cumulative tokens (blue), each scaled so its peak sits at 80 %. The header gives the quota used in the 24 h and the tokens (`usage_label`, `{0}` for the count, replaces the default text) |
| `footers` | under the cards, spanning cards `from`..`to`: `{ "usage": "claude", "detail": true }` shows tokens today / 7 days / 30 days (and today's input, output, cache read); or `items`, a row of values |
| `devices` | up to three, each a `name`, a `sub` line and up to four `rings` (as corner rings; `sub_unit` follows the `sub` value) |

`next_page_hotkey` shows the next page. The page shown is kept in `page.txt` in the log folder, so a
restart comes back to it; writing a page id into that file switches the page as well. A hotkey that
another program already holds is skipped and noted in `display.log`.

## External values

Anything that can write to the registry can put a number on the panel. With the default
`external` settings, value `n` is `HKCU\SOFTWARE\HWiNFO64\VSB\ValueRaw<n>`. This is where
[HWiNFO](https://www.hwinfo.com/)'s *Gadget* output writes the sensors you tick there, so board fans
that LibreHardwareMonitor cannot read can come from HWiNFO. Your own scripts can use indices that HWiNFO
does not:

```powershell
$key = 'HKCU:\SOFTWARE\HWiNFO64\VSB'
New-Item $key -Force | Out-Null
Set-ItemProperty $key -Name ValueRaw900 -Value '184.2'   # e.g. download speed in Mbps
```

A scheduled script that measures something every few seconds and writes it this way is all it takes. The
example layout uses 900–965 for network speeds, agent quotas and a second machine.

## Preview without the screen

```powershell
./agentpanel_display.ps1 -Png panel.png                     # from the running service
./agentpanel_display.ps1 -Png panel.png -State examples/demo_state.json
```

A state file has the same format as `/api/state`, plus an optional `"history": { "<source>": [values] }`
for the graphs.

## How it works

```
data service      agentpanel_service.ps1 + src/AgentPanelService.cs, AgentPanelShare.cs     elevated scheduled task
                  LibreHardwareMonitor, registry values, disks → http://127.0.0.1:8830/api/state
tray controller   agentpanel_display.ps1 -Watch + src/AgentPanelControl.cs   scheduled task, normal rights
                  tray icon and menu; starts the renderer once the service answers, restarts it if it exits
renderer          agentpanel_display.ps1 + src/AgentPanelRenderer.cs
                  polls the service every second, draws into a borderless window on the 1920×480 screen
                  and the desktop cards
settings window   agentpanel_display.ps1 -Settings + src/AgentPanelSettings.cs   started from the tray
                  the service's /settings page in a WebView2 window of its own
```

Each C# file is compiled once per content and PowerShell version, into `paths.build`. Logs are in
`paths.logs`: `service.log`, `display.log` (controller and settings window), `renderer.log`, and the log
of the elevated helper `restart_service.ps1`. `tools/measure_load.ps1` measures the
panel's CPU, memory and GPU use, or another program's with `-Process <name>`.

## Troubleshooting

- **No temperatures, "not elevated" in the corner.** The data service runs without administrator rights.
  Run `install.ps1` from an elevated PowerShell, or use **Restart data service**.
- **"no data" in the corner.** The service does not answer: see `service.log`. The first start
  compiles the C# and can take half a minute on a busy machine.
- **Nothing on the bar screen.** Windows does not report a 1920×480 screen; for example, it reports none
  while the monitors are asleep. The panel comes back by itself when the screen does.
- **External values missing.** Processes started from an MSIX-packaged app (some terminals and IDEs) see a private
  copy of `HKCU`. Start the service from its scheduled task.

## Licence

MIT, see [LICENSE](LICENSE). `get_dependencies.ps1` downloads LibreHardwareMonitorLib (MPL-2.0), SkiaSharp
(MIT) and Microsoft.Web.WebView2 (Microsoft's own licence, which allows redistribution) from nuget.org; none of
them is included in this repository.
