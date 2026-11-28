# monitorlock

A tiny Windows tray tool that keeps the windows on one monitor exactly where you put them, even when another monitor changes resolution.

## Why

Play a game in exclusive fullscreen at a lower resolution (say CS2 at 1920×1080 on a 2560×1440 screen) and Windows rearranges the desktop. Any monitor to the right of the main one gets moved, and the windows on it get pushed around. GPU scaling doesn't help, because Windows still sees the resolution change.

monitorlock remembers each window's position **relative to the monitor it's on**. When the layout changes, it puts the windows back on that monitor within a fraction of a second, without taking focus, so the game stays fullscreen.

## Use

- Run `MonitorLock.exe`. Its padlock icon appears in the tray. The lock is closed while any screen is locked and open when none are.
- **Left-click** the icon to open the panel. It shows your screens in their real layout, each with its own **padlock button**. Click a padlock to lock or unlock that screen. Any combination can be locked at once.
- Everything starts **unlocked**, unless **Remember locked screens** is on. Then the screens you had locked are locked again when monitorlock starts, and windows that open on them are picked up as they appear.
- The panel follows the Windows light or dark setting.
- **Right-click** for the quick menu (lock each screen, restore now, remember locked screens, exit).
- While a screen is locked, windows you move on it are remembered at their new spot, new windows opened there are added, and windows you drag to another screen are let go.
- Each restore is logged to `MonitorLock.log` next to the exe.

## Build

No SDK needed. Windows ships the C# compiler with .NET Framework 4.x:

```bat
build.bat
```

This produces `MonitorLock.exe`. It's a single file with no dependencies. The Inter font files and the paper-grain texture in `assets/` are embedded into it, and the icons are drawn in code.

## Limits

- It can't move windows that belong to programs running as administrator (Windows blocks that).
- Window positions are kept in memory. Remembered locks are restored per screen (by Windows display name, e.g. `DISPLAY1`), not per window. If Windows renumbers your displays, lock them again.

