# Perf Overlay

A very small always-on-top readout of your **FPS**, **CPU** and **GPU** (use and temperature) for Windows.

![The overlay in its different looks](docs/overlay.png)

It uses well under 0.1% of the CPU and 40 to 60 MB of memory. Clicks go straight through it, and it never takes focus from your game.

## What you need

- Windows 11, 64-bit. Windows 10 should work too, but it's untested.
- **FPS:** Intel's PresentMon service. It comes with Intel Graphics Software, or you can install [PresentMon](https://github.com/GameTechDev/PresentMon/releases) yourself. Tested with version 2.5.1.
- **CPU temperature:** ASUS laptops use ASUS's own sensor. Other PCs use the one Windows reports, if there is one.
- **GPU use and temperature:** an NVIDIA graphics card.

Anything your PC can't provide shows as "–". The rest keeps working.

It needs no admin rights and puts nothing inside your games. FPS comes from Windows' own frame events, which PresentMon reads.

## Install

1. Download `PerfOverlay.exe` from [Releases](../../releases).
2. Put it in a folder of its own. It keeps its settings next to itself.
3. Run it. It appears in the top left corner.

The program isn't signed, so Windows may warn you the first time. You can also [build it yourself](#build).

## Use

- **Ctrl+Alt+F** hides or shows it. So does opening the program again, for example from a desktop shortcut.
- Right-click its icon near the clock for the options:
  - three lines or one line
  - corner, text size and background
  - hide when there's no FPS to show
  - start with Windows
  - tell me about new versions

Temperatures turn yellow when warm and red when hot. When a laptop's NVIDIA GPU is asleep, it should show "off" without waking it up (that part is untested).

It may not appear over games in exclusive full screen. Borderless mode works. Web browsers show no FPS.

## Updates

Once a day it asks GitHub whether there is a newer version, and shows a small window if there is. You choose: update now, later, or skip that version. Nothing is downloaded before you say yes, the download is checked, and nothing about you or your PC is sent. It waits while a full-screen game is running. You can switch it off in the menu.

## Build

No extra tools needed. It uses the C# compiler that comes with Windows:

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

To build and run the self-test, which clicks through every option (quit the overlay first, or the shortcut check fails):

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1 -Out SelfTest.exe -Extra SelfTest.cs
.\SelfTest.exe test-output
```

The results are written to `test-output\result.txt`.
