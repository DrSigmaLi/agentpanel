# Changelog

## 0.3.2 — 2026-12-27

- Agent cards can show a reset notice on the panel and phone. A countdown shows the time left until the announced deadline in local time. An announcement never changes the measured quota or the regular reset.
- Click the source image to open the verified post or, when no forecast is active, the author's profile. Round avatars and wide transparent buttons are supported.
- Toggle the notice in the Agents settings without losing the source or artwork. The component requires a configured external source and is absent on a clean install.

## 0.3.1 — 2026-12-27

- Left-click the tray icon to switch pages directly, toggle configured desktop cards, pause or resume, or open settings. Right-click retains the full menu.
- Agent cards and the phone page can show quota collection status alongside the age of the last reading.

## 0.3.0 — 2026-12-25

- **Old values are not shown as current.** The renderer, the tray and the phone page now look at the time of the data, not
  only at whether the service answers: when a sensor hangs, the page says "no data" after 5 s and drops the values after a
  minute. Corner pages carry the mark too. `external.stale` does the same for external values whose source has stopped, and
  a device whose sensor hangs is shown as offline on the others.
- **One bad source no longer takes the rest along.** A failing sensor, an external value such as `NaN`, an unreadable log
  folder, a storage service that does not answer, a hub that does not answer while pairing, a reset time in milliseconds:
  each is left out, and everything else goes on. `12,5` is read as 12.5, no longer as 125.
- **The phone's hardware page works again** (broken since 0.2.0).
- **`config.starter.json`**, copied by `install.ps1` on a new computer, names no hardware; `device:self/...` is this computer.
- **The settings open with a configuration that has comments**, as `config.starter.json` does.
- **The settings of a new computer** no longer show a change to apply before anything was changed.
- **Paired devices that count no tokens** no longer spoil the data of every page.
- **`config.example.json` is the layout of the pictures**: an agents page, the hardware page, the wallpaper page and desktop cards.
  It names readings of this computer (`device:self/...`) wherever there is one. A state file's `from_now` gives reset times in
  seconds from now.
- **A new computer shows something at once.** Without a bar screen, cards appear in the corner of the main screen; the first page shows
  your agents, for which `usage.enabled` is now on in the first configuration (it was off). An existing configuration is not changed.
- **The age of a quota.** A card can name the time its quota was last read (`read_at`); past `read_max_minutes` (15) an amber line says how
  long ago that was.
- **The phone page** opens its port in the firewall only after it has got the port, so a port that another program uses is never opened.
- **README** shows what the panel is for; every option moved to [docs/GUIDE.md](docs/GUIDE.md).
- **A number too large for a computer from a paired device** (`1e999`) no longer empties every page, and more than all used is
  shown as 0% left, not as -4%.
- **A log folder that is away for a while**, on a drive that was not connected for example, is no longer counted again when it is back.
- **The data service answers only requests that name this computer** (127.0.0.1 or localhost), so a website cannot read it by
  letting its own name point here; and a saved configuration never changes `paths`, the folders the service loads its programs from.
- **Tests** for these cases, for token counts, quotas, devices, the settings and the drawing: `tests/run.ps1`.
- **Several devices.** With `share` on, the data services of several machines exchange their data through one of them, the
  hub: token usage is summed, each account's newest quota record wins, and every device's hardware can be shown on any
  panel. Devices are paired with a one-time code (`share.ps1`). `install.ps1 -ServiceOnly` sets up a device without a panel.
- **New sources.** `device:<id>/<reading>` names hardware readings without sensor ids, on this device too, and
  `quota:codex/...` is the Codex quota, read by the service itself from the session logs.
- `install.ps1` works in an ssh session (it took the workgroup for the user's domain) and stops when a task cannot be registered.
- **README overview picture** (`docs/overview.png`): the bar screen's pages, the phone page and desktop mode in one
  picture, drawn by the panel from demo data.
- **`-Png` for pictures.** A state file's `series` stands in for `/api/series`, so a page's charts draw without the
  service; `-Transparent` draws a corners page over nothing, for compositing.

## 0.2.1 — 2026-12-19

- **Agents page.** Quota bars count down: their length is the share left, green to red, with the mark at the time left.
  A card can have a third bar (`extra`), e.g. Claude's separate Fable weekly limit. The chart follows TokenMaster: quota
  left, token rate and cumulative tokens on one plot, each on its own scale, over a dotted grid. The 7-day bar, the main
  figure, is drawn thick, and the big figure sits on the name's line, leaving the chart more height. The device column
  takes up to 12 rings, four to a row; a ring's `divide` scales the number shown (e.g. MB to GB). Footers are a
  three-column table, label at each column's left and value at its right, the same on every card; a title is optional.

- **Token usage.** A third usage provider, `antigravity`, read from Antigravity's per-conversation SQLite
  databases through Windows' own `winsqlite3.dll` (no new dependency); `usage.antigravity` sets the folder. Claude
  usage can be split per login (`usage.claude_accounts`), from the Claude desktop app's session files.

## 0.2.0 — 2026-12-18

The panel without a bar screen: on a phone, as cards on the desktop, or full screen on any screen.

- **Phone page.** `/m` shows the pages on a phone or tablet, laid out for its screen. With `remote.enabled` the data
  service also serves it on `remote.port` of every address: GET only, each data request with an access key, and
  `install.ps1` adds a firewall rule for Private networks and the local subnet.

- **Desktop mode.** `desktop` puts corner areas on any screen as small topmost, click-through cards: clear of the taskbar,
  scaled with the screen, faded under the mouse, hidden behind a full-screen window, toggled by a hotkey or the tray
  menu. Without a bar screen the renderer draws only these. Three arrangements: `corners`, `group` (all at one anchor,
  vertical or horizontal) and `free` (anchor plus offset). The settings page's **Desktop** tab draws the chosen screen
  to scale and places the cards by dragging. The renderer writes the screens to `screens.json`, served as `/api/screens`.

- **Display mode.** A tray submenu chooses where the panel shows: the full-screen panel on any screen (`panel.screen`;
  a screen of another shape gets the panel scaled to fit and centred) or none, the desktop cards on any screen or
  none, and phones and tablets. The settings window's **Phone** tab turns the phone page on and off at once (the
  elevated data service opens the listener and the firewall rule; `POST /api/remote`), shows a QR code to scan, and
  warns when the network is Public. `agentpanel_display.ps1 -Settings -Section phone|desktop` opens it at a tab.

- **Settings window.** The settings open in a window of their own (WebView2, `agentpanel_display.ps1 -Settings`): one at a
  time, its own taskbar icon, dark title bar, size and place kept. `get_dependencies.ps1` fetches the WebView2 DLLs
  (`-Only` picks packages); without them the settings open in the browser as before.

- **Tray menu.** Reordered by use (status, Open settings, Page, Show on desktop, Pause; Troubleshoot ▸; Quit) and drawn
  in the Windows 11 style, dark or light with the system. A left click opens the settings.

- **Languages.** English and Chinese throughout: the panel and desktop cards (the renderer's own words and dates), the
  phone page, the settings (field names in English too) and the tray menu. `language` defaults to `"auto"`: Windows'
  display language, a phone's own on the phone page. A change takes effect at once (the menu is rebuilt, the settings
  page reloads, the renderer restarts).

- **Controller.** Ends a renderer left running by an earlier controller before starting its own, with one WMI query.

- **Removed:** switching to another panel program (`alternate`, `switch_panel.ps1` and its menu item).

## 0.1.1 — 2026-12-18

- **Pages.** Besides the columns panel, a page can be a **corners** page: the panel steps aside so the desktop
  wallpaper shows, and up to four small transparent click-through areas (a clock, or up to four rings) sit in the
  screen's corners. Pages switch with global hotkeys or a tray submenu; the page shown is kept in `page.txt`. Text
  with CJK characters falls back to Microsoft YaHei UI. `config.example.json` has a wallpaper page with corner areas.
- **Token usage and recorded values.** With `usage` the data service reads the local Codex and Claude Code session
  logs incrementally (only token-count lines, 10-minute totals per provider kept for 31 days) and serves them in
  `/api/state` as `usage` (today, 7 days, 30 days, today's input / output / cache read, the last 24 h). `record`
  samples chosen sources once a minute, keeps 24 h across restarts, and serves them at `/api/series`.
- **Agents page.** Four agent cards with 5-hour and 7-day quota bars and a 24-hour chart each, token-usage footers and
  a compact device column. A value may be `usage:<provider>.<field>`. Pages have static backgrounds of their own.
- **Settings page.** `/settings` in the browser: pages as tabs, a live preview drawn by the renderer from the unsaved
  draft, areas picked on it, content kinds and an editor for the values. Saving writes the configuration (the
  previous file kept as `.bak`; `POST /api/config` only with the panel's own header and origin) and restarts the
  panel with it; the controller reloads pages and hotkeys. The tray menu gets Settings.
- **Wallpaper Engine.** While a full-screen page covers the bar screen, that screen's wallpaper is closed, and opened
  again for a corners page; the controller gives it back on pause, on exit and after a renderer crash.
- **README:** the load measured per page.

## 0.1.0 — 2026-12-18

First public release.

- **Data service.** LibreHardwareMonitor sensors, external values read from the registry, and the disks are served as JSON
  on `127.0.0.1` (`/api/state`), and every sensor is listed at `/api/sensors`. Disk SMART data is read every 30 s, and
  disk activity comes from Windows' performance counters.
- **Native renderer.** SkiaSharp draws into a borderless window on the 1920×480 screen: fans 30 times a second,
  everything else 10 times a second. The window follows the screen and hides when the screen is gone.
- **Layout in JSON.** There are three column types (`rings`, `device`, `clock_storage`), and every value names a
  `lhm:` or `ext:` source.
- **Tray controller.** It keeps the renderer running, and its icon shows the state. The menu can pause the display,
  restart the renderer or the service, save a preview snapshot, open the logs, and switch to another panel
  program; the menu is in English or Chinese.
- **Install and dependencies.** `install.ps1` / `uninstall.ps1` register and remove the scheduled tasks;
  `get_dependencies.ps1` downloads LibreHardwareMonitorLib and SkiaSharp from nuget.org; `tools/measure_load.ps1`
  measures what the panel costs.
