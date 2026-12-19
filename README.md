# Freedom Fan: milestone 1

A lightweight fan controller for Windows: motherboard fan headers + NZXT Kraken (pump and radiator fans),
with its own control-panel window. Everything stays on your PC: the panel talks to the fan service
over 127.0.0.1, which nothing outside your computer can reach.

## What's in this milestone
- Background service (runs as a Windows service or from an admin terminal)
- Motherboard fan headers via LibreHardwareMonitorLib
- NZXT Kraken pump + radiator fan header via its own USB driver (no NZXT CAM needed)
- Per-fan modes: **Auto** / **Manual** / **System**
- Safety layer: critical temps or a stopped pump force fans to 100%; a dead sensor forces its fan to 100%
- Dashboard: live temps, fan cards, temperature and fan-speed graphs (10 min / 1 h / 24 h), settings, rename fans

Auto currently uses a smooth curve with hysteresis. The learning controller, calibration, Kraken screen
(pictures) and tray icon come in the next milestones.

## Get FreedomFan.exe
1. Double-click **Build FreedomFan.exe.bat**. If the .NET 8 SDK isn't installed, it opens the download
   page; install "SDK x64" once and run the .bat again. (Only needed to build. The exe itself runs on
   any Windows 10/11 x64 PC with nothing else installed.)
2. You get **dist\FreedomFan.exe**, one file with the dashboard built in.

Alternative: push this folder to a GitHub repo and GitHub builds the exe for you
(Actions tab -> latest run -> Artifacts).

## First test run
1. **Fully close NZXT CAM**, including its tray icon. CAM locks the Kraken.
2. Double-click **FreedomFan.exe** and accept the admin prompt. The control panel opens in Freedom Fan's
   own window (no browser). Closing the window stops Freedom Fan and hands the fans back to BIOS/Kraken.

On first run **every fan starts in System mode**, so Freedom Fan only watches. Check that:
- your CPU, GPU and **Kraken · Liquid** temps show up
- the **Devices** panel shows your Kraken with a USB id and firmware version
- every motherboard fan header you use has a card with a sensible RPM

Then switch one case fan to **Manual**, move the slider, and listen/watch the RPM change.
Do the same with **Radiator fans**, then the **pump**. Close the window: everything goes back to System.

## Run it in the background, starting with Windows
From an admin terminal next to the exe:
```
FreedomFan.exe --install
```
This copies the exe to `C:\Program Files\Freedom Fan`, installs it as a Windows service (restarted
automatically if it ever crashes) and opens the control panel. After that, fans stay controlled with the
window closed, and double-clicking FreedomFan.exe just opens the control panel. Remove with `FreedomFan.exe --uninstall`.
Settings live in `C:\ProgramData\Freedom Fan\config.json`.

## How the Kraken is kept safe
The Kraken only accepts liquid-temperature curves, so every speed Freedom Fan sends is a curve that's flat
at the chosen speed but climbs to 100% in the last 7 °C before the liquid critical temp (default 55 °C).
The cooler's own firmware enforces that, even if Freedom Fan crashes. "System" for the Kraken sends a
sensible built-in curve (pump 60% → 100%, fans 30% → 100% as liquid goes 30–45 °C).

## Untested parts (please report back)
This was written without access to a Windows machine, so the first run is the real test.
- **Kraken protocol**: ported from liquidctl / the Linux driver for Kraken Z3 / 2023 / 2024. If your
  Kraken shows as "unrecognised", send me the USB id from the Devices panel.
- **Motherboard headers**: if none show up, send me your motherboard model and the name shown before
  "· Fan Control" (the Super I/O chip).
- Build errors: paste the first few lines of output.
