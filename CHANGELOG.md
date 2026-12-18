# Changelog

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
