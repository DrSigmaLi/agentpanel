# Agent Panel

A status panel for a 1920×480 bar screen on Windows. It shows hardware sensors from
[LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor), the date and time,
your disks, and any numbers your own scripts publish, such as the usage quotas of coding agents
or another machine's load. It is drawn natively with [SkiaSharp](https://github.com/mono/SkiaSharp),
and its tray icon shows whether everything is running.

![Agent Panel on a 1920×480 screen](docs/screenshot.png)

*The screenshot is drawn from `examples/demo_state.json` with `config.example.json`.*

- **Light.** Measured on one machine (2026-12-18, 30 s per page, the machine otherwise half busy): the
  whole panel, sensors and token-usage scanning included, costs about 17 % of one CPU core on the
  columns or agents page and 3 % on a corners page, and about 390–440 MB of memory. Fans are redrawn
  30 times a second, the rest of a full page 10 times a second, a corners page once a second; disk SMART
  data is read every 30 s, and disk activity comes from Windows' performance counters. The first
  token-usage scan of a large log history reads all of it once (67 GB in 145 s on that machine).
- **No build step.** Three C# files are compiled by PowerShell's `Add-Type` on first start and cached, so no
  .NET SDK is needed.
- **Laid out in JSON.** Columns, gauges, bars and the sensors behind them are set in one configuration file.
- **Looks after itself.** A tray controller keeps the renderer on the bar screen. The panel follows the
  screen when Windows rearranges displays, and hides when the screen is gone.

## Requirements

- Windows 10 or 11, with a 1920×480 screen as part of the desktop. The panel finds the screen by its size.
  The font is Segoe UI Variable Display, which comes with Windows 11.
- [PowerShell 7](https://github.com/PowerShell/PowerShell) (tested with 7.6).
- Administrator rights once, to install. The data service then runs elevated at every sign-in: CPU and
  memory temperatures and disk SMART data need it.

## Install

In an elevated PowerShell 7, inside the cloned folder:

```powershell
./get_dependencies.ps1   # LibreHardwareMonitorLib and SkiaSharp from nuget.org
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

Open <http://127.0.0.1:8830/settings> (or **Settings…** in the tray menu). Pick a page in the tabs; the
preview shows it as the panel would draw it, from live data, including edits not yet applied. Click an
area of the preview to choose what it shows: a corner's kind (clock, quota rings, device rings, empty),
a column's kind, and the values in it, each with a picker of every value the data service has and its
current reading. **Apply to screen** saves the configuration (the previous file is kept as
`config.json.bak`); the panel restarts with it within a few seconds, and the tray reloads the pages and
hotkeys. The gear holds the language, the next-page hotkey, usage scanning and the recorded values.

The page writes only through the data service on `127.0.0.1`, and the service accepts a change only
with its own request header and from its own origin, so another web page in the browser cannot change
the configuration.

## The tray icon

Windows 11 puts a new tray icon in the overflow area (the `^` button). To keep it on the taskbar, open
*Settings → Personalization → Taskbar → Other system tray icons*. The dot in the icon shows the state:

| Dot | Meaning |
|---|---|
| green | running |
| amber | the renderer is starting, or the data service is not elevated (no temperatures) |
| red | the data service has not answered for 5 s |
| grey | paused, or switched to the alternate panel program |

The menu has these items:
- pause or resume the display;
- restart the renderer;
- restart the data service (UAC);
- **Preview snapshot**, which saves the current frame as a PNG and opens it (also on double-click);
- open the log folder;
- switch to another panel program and back, when `alternate` is configured (UAC);
- exit until the next sign-in.

Set `"language": "zh-CN"` for a Chinese menu.

## Configuration

`~/.config/agentpanel/config.json` overrides the defaults below. Every script also takes `-Config <file>`.
A path starting with `~/` is under your home folder; a relative path is relative to the configuration file.

| Key | Default | Meaning |
|---|---|---|
| `port` | `8830` | the data service listens on `127.0.0.1:<port>` |
| `language` | `"en"` | tray menu language: `"en"` or `"zh-CN"` |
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
| `alternate` | `null` | another panel program the tray can switch to: `{ "name": "InfoPanel", "process": "InfoPanel", "tasks": ["InfoPanel"] }`. Its scheduled tasks are enabled and started when switching to it, stopped and disabled when switching back |
| `columns` | see the example | the layout, left to right |

### Values

Every number on the panel names its source:

- `"lhm:<id>"` is a LibreHardwareMonitor sensor, for example `"lhm:/amdcpu/0/temperature/2"` (see `/api/sensors`).
- `"ext:<n>"` is an external value, read from the registry every second.

### Columns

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
| `agents` | up to four cards: `name`, `org`, and sources `left7` (7-day quota left, %), `week_left` (time left in the week, %), `reset7` (Unix s), `left5`, `window5`, `reset5` (the same for a 5-hour window). Each window is a bar of the share used with a white mark at the time elapsed. `chart`: `{ "series": "<source>", "invert": true, "title" }` draws a `record`ed source over 24 h (`invert`: 100 − value), or `{ "usage": "claude" }` the provider's tokens per 10 minutes |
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
data service      agentpanel_service.ps1 + src/AgentPanelService.cs     elevated scheduled task
                  LibreHardwareMonitor, registry values, disks → http://127.0.0.1:8830/api/state
tray controller   agentpanel_display.ps1 -Watch + src/AgentPanelControl.cs   scheduled task, normal rights
                  tray icon and menu; starts the renderer once the service answers, restarts it if it exits
renderer          agentpanel_display.ps1 + src/AgentPanelRenderer.cs
                  polls the service every second, draws into a borderless window on the 1920×480 screen
```

Each C# file is compiled once per content and PowerShell version, into `paths.build`. Logs are in
`paths.logs`: `service.log`, `display.log` (controller), `renderer.log`, and the logs of the two
elevated helpers `restart_service.ps1` and `switch_panel.ps1`. `tools/measure_load.ps1` measures the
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

MIT, see [LICENSE](LICENSE). `get_dependencies.ps1` downloads LibreHardwareMonitorLib (MPL-2.0) and SkiaSharp
(MIT) from nuget.org; neither is included in this repository.
