# Freedom Fan

*by Eack171*

Freedom Fan: a lightweight, free Windows fan controller for motherboard fans and NZXT Kraken coolers. Learning Auto mode, custom curves, profiles, schedules, fan health and Kraken screen control. Made with AI for personal use.

## Screenshots
*Shown with sample data.*

| Fans | Kraken screen | Settings |
|---|---|---|
| ![Fan cards with Auto, Curve and Manual modes](docs/screenshots/fans.png) | ![Kraken screen controls with a picture and temperatures](docs/screenshots/kraken.png) | ![Settings window on the Cooling page](docs/screenshots/settings.png) |

## Download

Get **FreedomFan.exe** from the **[latest release](https://github.com/eack171/FreedomFan/releases/latest)**.
It's one self-contained file: nothing else to install on Windows 10/11 (x64).

1. **If you have an NZXT Kraken, fully close NZXT CAM** (tray icon too). Only one program can drive the Kraken.
2. Double-click **FreedomFan.exe** and accept the admin prompt. (Windows may say "Unknown publisher"
   because the exe isn't code-signed: click **More info → Run anyway**.)
3. The control panel opens in Freedom Fan's own window, and a temperature icon appears in the taskbar tray.

On first run **every fan starts in System mode** (the BIOS keeps control), so Freedom Fan only watches
until you switch a fan to Auto or Manual.

## Features

### Fan control
- **Per-fan modes**
  - **Auto**: follows a temperature of your choice (CPU, Kraken liquid, GPU, or any other sensor), or
    **several at once**: tick more than one and the fan runs for whichever is hottest, each judged
    against its own setpoints (e.g. case fans following CPU + GPU respond to gaming on either).
  - **Manual**: a fixed speed you set with a slider.
  - **System**: hands the fan back to the BIOS (or, for the Kraken, to a sensible built-in curve).
- **Rename** any fan (✎ on its card) and any temperature sensor (Settings → Sensor names).
- **Calibrate** (per fan, or *Calibrate all*): measures the fan's speed at each setting (waiting for
  the speed to settle, not a fixed delay), finds where it stops and where it restarts from a standstill,
  and sets its Minimum safely above both. The card shows the measured speed curve, and a warning if
  the speed barely changes (usually a 3-pin fan on a header in PWM mode; switch it to DC in the BIOS).
- **Rearrange** the fan cards by dragging the ⠿ handle in a card's top-left corner. The order is saved
  (and included in settings backups).
- **Identify**: spins one fan up, down and up again over about 8 seconds so you can see which one it is.
- **Hide**: removes a fan card from the list without changing how that fan is controlled. Empty
  headers (nothing plugged in) are tucked away automatically. Use *Show N hidden fans* to see them again.
- **Fan type**: fans don't report their brand or model, so after calibration the card describes the
  fan from its measured speed instead (for example "likely a 120 mm fan").

### Learning Auto mode
- Auto learns from normal use, separately for every fan:
  - how warm things usually settle at each level of CPU load (idle / light / busy / heavy), and
  - how much that fan actually cools what it follows ("+10% speed ≈ −1.6 °C").
- Once a fan has learned enough, Auto runs it at the **quietest speed that holds your target**. It also
  reacts when CPU load changes for more than a few seconds, so fans rise as a game starts, before
  temperatures climb.
- Until then (and if you turn learning off) Auto uses the **setpoint curve**: minimum speed at or below
  **Idle**, rising to 100% at **Max**.
- **Quiet ↔ Cool** (Settings) chooses how close to Max the learned Auto lets temperatures sit.
- **Responsive ↔ Calm** (Settings → Cooling) stops fans ramping up and down under a changing load.
  Toward Calm, Auto:
  - smooths spiky temperatures (Ryzen CPUs jump several degrees for a second or two) and CPU load
  - only plans for a heavier or lighter load once it has lasted a while
  - holds a speed for a while after raising it before slowing down again
  - ignores changes of just a few percent

  Near a sensor's Max it always uses the real temperature, so fans still speed up straight away when
  it matters. And once everything a fan follows is back at or below its Idle setpoint, the fan goes
  straight back down to its minimum (at the normal slow-down rate), whatever the calm setting. The default leans calm (60).
- The **What Auto has learned** panel shows each fan's progress, its learned effect, and your usual
  temperatures. Learning can be reset per fan or all at once.

### Setpoints (Settings → Cooling)
| Sensor | Idle | Max |
|---|---|---|
| CPU | 50 °C | 75 °C |
| Liquid | 30 °C | 42 °C |
| Other sensors | 40 °C | 70 °C |

GPU fans are left to the graphics driver (AMD/NVIDIA) unless you turn on **Settings → Control GPU fans
too**. Then GPU fans get their own cards (Auto follows the GPU temperature by default) and a GPU over its
Max + 5 °C forces fans to 100%. Not every card allows apps to set its fans (many AMD RX 7000 cards keep
it in firmware); Settings → Diagnostics says if yours doesn't. The GPU row (50 / 80 °C) appears in Settings
when GPU fan control is on or a case fan follows a GPU temperature.

### Safety
- A **CPU or liquid sensor 5 °C above its Max** forces every fan to 100% (in every mode except System).
- **Kraken pump at 0 RPM** for 3 seconds: every fan to 100%, with an alert.
- **A fan's temperature source stops reporting**: that fan goes to 100%.
- **Kraken firmware backstop**: every speed sent to the Kraken also ramps to 100% near the emergency
  liquid temperature, enforced by the cooler itself even if Freedom Fan crashes.
- **Calibration** stops automatically if a safety rule kicks in.
- **On exit**, every fan goes back to BIOS / Kraken control.

### NZXT Kraken (optional)
- **Detected automatically.** On a PC without a Kraken, set **Settings → NZXT Kraken → This PC doesn't
  have one** and Freedom Fan stops looking for it.
- **Control:** pump and radiator fans (the fan header on the pump), plus the liquid temperature reading.
- **Kraken screen panel:**
  - **Show:** the Kraken's own liquid-temperature screen, the **animated Freedom Fan logo** (its blades
    spin faster as your radiator fans speed up), **your own picture or GIF**, or a flag-themed
    **Info screen** with big readouts.
  - **Readouts** (on the info screen, or on top of the logo/picture): one temperature, two
    temperatures (e.g. CPU and liquid), a clock (12 or 24 hour, optionally with a temperature), or fan speeds.
  - **Labels:** type your own text for the label next to each readout (up to 16 characters, e.g. "CPU"
    instead of "Core (Tctl/Tdie)"), leave it blank for the automatic name, or switch labels off to show
    just the numbers.
  - **Colour temperatures** (on by default): a temperature turns amber above its Idle setpoint and red
    within 3 °C of its Max, on the info screen and on top of the logo or a picture.
  - **Text size**: 60–200%. Text that would run off the round screen is shrunk to fit.
  - **Text position** on a logo or picture: top, middle or bottom, with or without the dark background
    behind it (without it, the text gets a shadow so it stays readable).
  - **Picture fit** (for your own picture/GIF): *Fill screen* (crop the edges), *Whole picture* (fits
    entirely inside the round screen) or *Stretch*, plus **zoom** (50–300%) and **move** sliders to
    line it up. *Reset* puts it back to fill-screen and centred.
  - **Rotate** 0/90/180/270° and **brightness**.
- **Tested on:** Kraken (2023) / "Kraken Base", firmware 2.x. Other Z3 / 2023 / 2024 models should
  work for cooling. Screen control currently needs the Kraken (2023).

### Taskbar tray icon
- **Shows a live temperature.** Pick which one by right-clicking the icon or in Settings.
- **Two styles:**
  - **Clear** (default): the biggest, crispest number the icon allows, in a tall narrow font, with a thin
    red-white stripe along the bottom. Its background colour is the status: navy when fine, amber above
    Idle, red at Max.
  - **Flag:** stars and stripes; the number turns gold above Idle and the icon goes red at Max.
- **Always sharp:** drawn at exactly the size Windows uses for your display scaling.
- Left-click opens the control panel. Closing the window keeps Freedom Fan running in the tray (can be
  turned off in Settings).

### Themes (Settings → Appearance)
- **Presets:**
  - **Freedom** (stars and stripes)
  - **Betsy Ross** (13-star circle, colonial colours)
  - **Don't Tread on Me** (Gadsden yellow with the rattlesnake and motto)
  - **Trump Gold** (black and gold everywhere, including graphs and the tray icon)
  - **America 250th** (stars and stripes with a gold 250 medallion and 1776–2026, gold accents)
  - **Plain**
- **Title lettering** matches the theme: starry blue and striped red/white for Freedom, colonial stars and
  stripes for Betsy Ross, rattlesnake scales for Don't Tread on Me, polished gold for Trump Gold, and one
  continuous medallion gold for America 250th. Your own presets use their own flag colours.
- **Top bar:** the Freedom Fan name sits on its own, next to a realistic waving flag on a pole (correct
  proportions, all 50 stars, Betsy Ross circle, detailed Gadsden rattlesnake), with a thin red-white-blue
  line under the bar.
- **Built-in themes are locked.** *New preset from this…* makes your own copy, which you can fully edit
  (14 colour pickers plus the top-bar style), rename or delete. Up to 20 of your own presets.

### Control panel
- An American-flag top bar and your key temperatures always on show, then these tabs:
  - **Fans**: fan cards (with *Calibrate all* and *All → System* above them) and *What Auto has learned*.
  - **Graphs**: temperature and fan-speed graphs (10 min / 1 h / 24 h).
  - **Kraken**: the Kraken screen controls. The tab is greyed out when no Kraken is connected or
    Kraken support is switched off.
  - **Health** (only when fan health tracking is on): see below.
- **First-run setup guide** on a fresh install: shows the hardware it found, lets you name each fan (with
  Identify) and mark empty headers, calibrates, picks Auto or BIOS control and a profile, and turns on
  Start with Windows and update checks. Fans stay on BIOS control until you finish. Run it again any time
  from Settings → General.
- **Search settings**: type in the box at the top of Settings (e.g. "tray", "curve", "kraken") and click a
  result to jump straight to it.
- **Settings** has a menu down the side, one page at a time: General (Windows, profiles and tray icon), Cooling
  (setpoints, Auto mode, and an *Advanced* section for smoothness), Schedules, Fan health, Notifications, Appearance,
  Sensor names, Hardware (Kraken and GPU options), Diagnostics (detected hardware and Copy diagnostics) and Updates & backup.
  Settings save the moment you change them ("Saved ✓").
- **Copy diagnostics** (Settings → Diagnostics, along with the detected hardware and an **Open log folder** button) gathers everything needed to troubleshoot, including recent errors.

### Warnings
- Each warning has **Hide** (until it clears and happens again) and **Don't warn again**. Muted warnings
  are listed in Settings → Notifications, where *Show again* brings one back. Safety warnings
  (something too hot, the pump stopped) can be hidden for now but never muted, and the safety action
  itself always happens.
- **0 RPM is only a problem when a fan should be spinning.** Many fans stop on purpose at low speeds
  (zero-RPM / semi-passive fans). Freedom Fan learns this: when a fan that sat at 0 RPM spins up by itself
  once it's asked for more, it remembers that resting below that speed is normal ("rests below N%" on
  its card). It only warns when a fan reports 0 RPM while set well above that (at least 50%, and
  above where calibration found it restarts) for 8 seconds.

### Top readouts
- Click **✎** next to the temperatures at the top of the window to pick which ones show and in what order.
  *Back to the usual ones* restores the CPU / GPU / liquid default.

### Profiles
- **Auto / Quiet / Balanced / Cool** at the top of the window, in the tray icon's menu, and optionally with
  **Ctrl+Alt+0 / 1 / 2 / 3** (Settings → General).
  - **Auto** (default) lets Auto do all the work: your normal Quiet ↔ Cool setting, and schedules apply.
  - **Quiet**, **Balanced** and **Cool** are fixed and stay on until you switch back to Auto.

### Custom fan curves
- A fourth mode on each card, **Curve**: draw your own temperature → speed curve. Drag points,
  double-click to add one, right-click a point to remove it. The graph shows the current temperature
  and shades the area below the fan's safe minimum. Safety still forces 100% when something gets too hot.
  *Auto* goes back to the normal (setpoint and learning) behaviour.

### Linked fans
- **Link…** on a fan card joins it with others (for example all front intakes). Linked fans show as one
  card and move together: mode, speed, curve and what they follow are shared. Each keeps its own name and
  safe minimum. The pump can't be linked.

### Notifications (optional, Settings → Notifications)
- Off until you turn on **Show Windows notifications**. Then you can choose: a temperature staying above
  its Max for 30 seconds, a fan or the pump stopping, and a fan's health turning to "Needs attention".
  They come from the tray icon, and repeats are held back so you aren't flooded.

### Waking from sleep
- After the PC sleeps or hibernates, Freedom Fan re-connects to the fan chip and the Kraken (screen
  included) and takes control again, since both can come back reset.

### Schedules (optional, Settings → Schedules)
- Off until you turn on **Use schedules**. A Quiet, Balanced or Cool profile picked by hand takes priority over a
  schedule's cooling choice (its fan limit and screen dimming still apply). Add as many as you like, each with a name, days, and a start
  and end time (an end earlier than the start runs past midnight, e.g. 23:00–07:00).
- While a schedule is active, Auto runs **Quiet**, **Normal** (your usual setting), **Cool**, or a
  **Custom** Quiet ↔ Cool balance. Optionally it can also **limit case fans** to a top speed (the pump is
  never limited) and **dim the Kraken screen**.
- The top bar shows which schedule is active. Safety always wins: a schedule never stops fans speeding up
  when something gets too hot.

### Fan health (optional, Settings → Fan health)
- Off until you turn on **Track fan health**, which adds a **Health** tab.
- While a fan holds a steady setting, Freedom Fan averages its RPM for that setting each day. After about a
  week it knows what's normal for that fan, and from then on compares the latest week with it:
  - **Healthy**: running at its normal speed.
  - **Check soon**: 5% or more slower than it used to be (usually dust).
  - **Needs attention**: 12% or more slower, or it stopped unexpectedly this week.
- Each fan also shows a graph of its daily RPM, run time this week and unexpected stops.
  After cleaning or replacing a fan, press **I cleaned it** so the next week becomes its new normal.
- **Acknowledge** clears a "Check soon" or "Needs attention" flag you already know about (the card shows
  *Acknowledged* and no more notifications are sent for it). It comes back by itself if the fan gets
  worse: another unexpected stop, or a further 3% slowdown. *Undo* brings the warning back straight away.
- The history stays on this PC (`health.json` next to the settings). *Clear health history* deletes it.

### Start with Windows, updates and backups
- **Start with Windows** (Settings): Freedom Fan runs as a background service from
  `C:\Program Files\FreedomFan`, keeps controlling fans with the window closed, restarts itself if it ever
  crashes, and shows the tray icon at login.
- **Updates:**
  - **Update now** appears when a newer build is out (it checks shortly after start, every hour, whenever you open the window, and when
    the network comes back; a failed check is retried within a few minutes). When a new build is found,
    the tray icon pops a notification. Click it to open Freedom Fan and update.
  - While updating, a progress bar shows the time left: download (from the measured speed), install,
    then the restart, which is timed on your PC so the estimate improves with every update.
  - After the restart, **What's new** lists the changes in every build since the one you had.
  - **Install update from file** installs a FreedomFan.exe you downloaded yourself.
  - Either way, your settings, fan names, calibration and learning carry over.
- **Back up / Restore settings**: everything in one `.json` file, including which sensor each fan follows.
- Settings are stored in `C:\ProgramData\FreedomFan\`.

### Uninstalling
Settings → Updates & backup → **Uninstall Freedom Fan…**. It offers to save a settings backup first, and nothing
is removed until that backup is saved. You can also keep your settings on the PC, so reinstalling picks up where you
left off. A backup file holds your fan names, modes, curves, calibration, schedules and themes; learning, health history
and the Kraken picture are only kept with *Keep my settings on this PC*. To come back later, restore the backup from
the first page of the setup guide. Don't just delete the files: Windows would keep trying to start the service.

## Security
- The background service runs with full system rights, so it only accepts changes from Freedom Fan's own
  window. A secret key is kept in a file only Administrators and SYSTEM can read. Other programs can
  read temperatures but can't change fans, settings or install anything.
- Updates are checked against GitHub's published checksum, and anything that isn't a Freedom Fan build
  is refused.

## Security
- The control panel only listens on this PC (127.0.0.1), and only answers requests addressed to it.
- Changes need a secret key that only SYSTEM and administrators can read, so websites and ordinary
  programs can't change your fans.
- The settings folder (`C:\ProgramData\FreedomFan`) is locked so only SYSTEM and administrators can change
  it. Anything planted there by a non-admin account (links, or files it owns) is removed at startup.
- Updates come only from this repository, over HTTPS, and must match the release's checksum and be a
  Freedom Fan build. Builds aren't code-signed, so Windows shows an "unknown publisher" warning.
- Fan chip access goes through LibreHardwareMonitor and its PawnIO driver (not the old WinRing0 driver
  that Windows Defender flags).

## Command line
```
FreedomFan.exe               open the control panel (starts the fan engine if the service isn't running)
FreedomFan.exe --install     install the background service (same as Settings → Start with Windows)
FreedomFan.exe --uninstall   remove Freedom Fan; fans go back to BIOS / Kraken control (settings are kept)
                             add --delete-settings to delete those too
FreedomFan.exe --tray        start in the tray only (used at Windows login)
```

## Troubleshooting
- **⚠ Playing games with FACEIT anti-cheat (e.g. Counter-Strike 2 on FACEIT):** Freedom Fan reaches the
  motherboard's fan chip through LibreHardwareMonitor's **PawnIO** driver, and FACEIT currently blocks
  PawnIO (its signing certificate was also used to sign cheat software). This affects every fan tool
  that uses it, FanControl included, and only PawnIO's developer can fix it. If you play on FACEIT, you'd
  need to uninstall PawnIO (it's listed in Windows' Apps) and restart, which means Freedom Fan can't
  control motherboard fans or read the CPU temperature. Other anti-cheats aren't known to have a problem with it.
- **Kraken not detected / not answering:**
  - Quit NZXT CAM completely.
  - Then fully power off (switch the PSU off for 30 s), because the Kraken stays powered through normal restarts.
  - If NZXT CAM can't see it either, check the Kraken's USB and SATA power cables.
- **"Reconnecting…" / "The Freedom Fan service isn't running":** the window lost touch with the background
  service that runs the fans. Short drops (waking from sleep, an update restarting it) clear by themselves
  and show nothing. If it stays down for 20 seconds, a banner offers **Start it**. Problems are saved to
  `errors.log` in the settings folder, so **Copy diagnostics** shows what happened even after a restart,
  and after an unexpected stop Freedom Fan says so for the first 10 minutes once it's running again.
- **One copy only.** The installed copy in `C:\Program Files\FreedomFan` is the one that runs. If you open a
  FreedomFan.exe from anywhere else (Downloads, the Desktop, an old shortcut) and it's newer, it upgrades the
  installed copy first; either way it hands over to the installed one, so an old download can't take over.
- **Only the service runs the fans.** If the service is installed but not answering when you open Freedom
  Fan (it's starting, restarting after an update, or stopped), the window waits up to 30 seconds and starts
  the service if needed. It never runs a second copy of the fan engine, which would fight the service over
  the fans and the Kraken.
- **After an update** the tray icon (and the window, if open) restarts itself on the new version within a
  few seconds of the service coming back, so they never keep running the old one. Problems in the tray icon
  or window are saved to `errors.log` as well, tagged `[window]`.
- **"Your settings file was damaged":** this is safe start. If the settings file can't be read (for example
  after a power cut mid-save), Freedom Fan keeps a copy of it (`config.damaged-….json`) and restores the
  last copy that saved cleanly. If there isn't one, it starts with every fan on BIOS control and asks you to
  restore a backup or run the setup guide.
- **A motherboard fan doesn't appear:** send the output of **Copy diagnostics**.
- **Something failed:** the error is shown where it happened and listed under *Recent errors* in
  Copy diagnostics.

Built on [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor),
[HidSharp](https://www.zer7.com/software/hidsharp) and [uPlot](https://github.com/leeoniya/uPlot);
the Kraken protocol is ported from [liquidctl](https://github.com/liquidctl/liquidctl).

## License
Freedom Fan is released under the [MIT License](LICENSE). Copyright (c) 2026 Eack171.

It's built with these open-source libraries, which keep their own licenses:
- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor): MPL-2.0
- [HidSharp](https://www.zer7.com/software/hidsharp): Apache-2.0
- [uPlot](https://github.com/leeoniya/uPlot): MIT
- Microsoft .NET and WebView2: Microsoft's licenses
- The Kraken USB commands follow the protocol notes in [liquidctl](https://github.com/liquidctl/liquidctl) (GPL-3.0); no liquidctl code is included.

