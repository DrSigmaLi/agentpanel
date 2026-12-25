# Agent Panel

**Your coding agents and your PC, always in view: tokens and quotas of Claude Code, Codex and Antigravity beside
temperatures, load, network and disks, on a small bar screen, a corner of your desktop, or a phone.**

For Windows. No account, no telemetry; your numbers stay on your own computers.

[中文说明](README.zh-CN.md) · [Guide](docs/GUIDE.md) · [Changes](CHANGELOG.md)

![Agent Panel: three pages on a 1920×480 bar screen switched by hotkeys, the same pages on a phone, and cards floating over any desktop as a click-through layer](docs/overview.png)

*Drawn by the panel itself from demo data: the names and numbers are invented; the agents whose tokens it can count are the three
named above. The wallpaper is the Wallpaper Engine scene
[cyberpunk edgerunners](https://steamcommunity.com/sharedfiles/filedetails/?id=2885492021) from the Steam Workshop; Cyberpunk:
Edgerunners and its characters belong to CD PROJEKT RED and Studio Trigger. Agent Panel's licence does not cover it.*

## What works by itself, and what does not

| | |
|---|---|
| **By itself** | the token counts of Claude Code, Codex and Antigravity, read from the logs they keep on your computer, and Codex's quota from the same logs; load, memory, network, disks and NVIDIA cards |
| **With the [PawnIO](https://pawnio.eu/) driver** | the processor's temperature, power and clock |
| **With a small script of yours** | the quotas of Claude and Antigravity, and any other number you want to see. [Any program that writes to the registry](docs/GUIDE.md#external-values) can put one on the panel |

## Start

In a PowerShell 7 window opened **as administrator**:

```powershell
git clone https://github.com/DrSigmaLi/agentpanel; cd agentpanel
./get_dependencies.ps1      # three libraries from nuget.org
./install.ps1               # starts the panel, now and at every sign-in
```

A 1920×480 screen shows the panel within half a minute. **No such screen?** Cards appear in the corner of your main
screen; other places are in the tray icon's menu (it may be behind `^`), under **Display mode**. `./uninstall.ps1` takes it all off again.

The first page shows your agents, the second your computer; `Ctrl+Alt+0` or the tray menu switches. If you do not want the agents'
logs read, switch off **Scan token usage** in the settings (left click on the tray icon, then the gear) and restart the data
service from the tray menu.

[What you see first, and what to do when something is missing](docs/GUIDE.md#install)

## Why

### You see the limit before you hit it

![The agents page on a 1920×480 bar screen: two Claude logins, Codex and Antigravity, each with 5-hour and 7-day quota bars, a 24-hour token chart and totals, and the load of two computers](docs/pictures/agents-en.png)

Each window is a bar that empties: the coloured part is the quota you have left, the white mark is the time you have left.
Colour ahead of the mark means you can go on; behind it, slow down. Several logins of one tool each get a card of their own.

### Your whole machine at a glance

![The hardware page: agents, a server, processor, graphics card, this PC, the clock and four disks](docs/pictures/hardware-en.png)

Sensors come from [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor), board fans from
HWiNFO if you use it. A second computer can send its load too.

### It goes where you look

![Cards in the corner of an ordinary desktop, and the same pages on a phone](docs/pictures/anywhere-en.png)

No bar screen needed. **Desktop cards** float in a corner, let clicks through and fade under the mouse. The **phone page**
opens with a QR code on any phone or tablet in your network. On a bar screen, a third page leaves your wallpaper free:

![The wallpaper page: a picture with the clock and small rings in its corners](docs/pictures/wallpaper-en.png)

## Set it up by clicking

Click an area of the live preview, choose what it shows, apply.

![The settings: a preview of the hardware page with one column selected, and the list of values it shows](docs/pictures/settings-en.png)

## All it does

**Shows**
- An agents page, a page of columns, a page that only uses the corners; switched with hotkeys or from the tray
- 5-hour and 7-day windows, a third bar for a separate limit, a 24-hour chart, tokens today, in 7 and in 30 days
- Processor, graphics card, memory, network, fans; per disk the space, temperature, reading and writing
- English and Chinese

**Places**
- A 1920×480 screen, or any other scaled to fit
- Desktop cards: in the corners, as a group, or free; hidden while a game or a film fills the screen
- Phones and tablets, behind a key, for your local network only

**Runs**
- A settings window with a live preview; everything is also one JSON file
- Several computers share their numbers through one of them, paired with a one-time code
- A tray icon that says whether all is well, and restarts what has stopped
- No build step and no .NET SDK: PowerShell compiles the sources once

Every option is in the [guide](docs/GUIDE.md).

## Good to know

- **Windows only**, with PowerShell 7. The data service runs as administrator, because the sensors require it.
- **It uses some power.** Measured on one computer: about 17 % of one processor core on a full page, 3 % on the wallpaper
  page, and about 400 MB of memory ([how it was measured](docs/GUIDE.md#what-it-costs)).
- **It cannot ask Claude or Antigravity for your quota.** It never signs in to anything.
- Antigravity does not document its files: an update may break its token count.
- Early days: version 0.3, made for one desk and in use there. It has not been tried on Windows 10.

## Privacy

The agents' logs hold your conversations. Agent Panel reads them for the token counts and keeps the counts, the times and
the names and folders of the log files, on this computer; no text of a conversation. It sends nothing to the internet; only
`get_dependencies.ps1` goes online. The data service answers this computer only, until you switch on the phone page or sharing. [Details](docs/GUIDE.md#privacy-and-network-access).

## Changes and questions

What changed is in the [change log](CHANGELOG.md).
Something missing or broken? [Open an issue](https://github.com/DrSigmaLi/agentpanel/issues).

MIT licence. The libraries it downloads have their own: LibreHardwareMonitorLib (MPL-2.0), SkiaSharp (MIT), WebView2 (Microsoft).
Agent Panel is not connected with Anthropic, OpenAI or Google.
