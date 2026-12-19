# BrightBar

A small menu bar / system tray app with a brightness slider for every screen:
the laptop's own display and external monitors.

## Download

Get the latest version from the [Releases page](../../releases/latest):

- **Mac** (macOS 13 or later, Apple Silicon or Intel): `BrightBar-macOS.zip`. Unzip it and
  drag **BrightBar.app** into Applications. The app isn't notarized by Apple, so the first
  time you open it macOS blocks it: open **System Settings → Privacy & Security**, scroll
  down, and click **Open Anyway** next to BrightBar.
- **Windows** (10 or 11): `BrightBar-Windows.exe`. Nothing to install; double-click it.
  If SmartScreen warns about an unknown publisher, click **More info → Run anyway**.

The sun icon appears in the menu bar (Mac) or the system tray (Windows; it may start
under the **^** arrow).

| | macOS (`macos/`) | Windows (`windows/`) |
|---|---|---|
| Lives in | Menu bar (sun icon) | Notification area / tray (sun icon) |
| Laptop screen | Apple DisplayServices (same as the brightness keys) | WMI `WmiMonitorBrightness` (same as Windows' slider) |
| External monitor | DDC/CI over IOAVService (Apple Silicon) | DDC/CI via the Monitor Configuration API (`dxva2`) |
| No DDC (most TVs, some adapters) | Software dimming (gamma) | Software dimming (click-through overlay) |
| Launch at login | Toggle in the panel | Toggle in the panel (HKCU `Run` key) |

## Keyboard shortcuts

Work from any app; each press moves brightness to the next 10% mark and shows a small
level indicator on that screen. Hold the keys to keep going.

| | macOS | Windows |
|---|---|---|
| Screen under the mouse pointer | ⌃⌥↑ / ⌃⌥↓ | Ctrl+Alt+↑ / ↓ |
| All screens | ⌃⌥⇧↑ / ⌃⌥⇧↓ | Ctrl+Alt+Shift+↑ / ↓ |

If another app already uses one of these, the panel says so. (Some older Intel graphics
drivers use Ctrl+Alt+arrows to rotate the screen; turn those hotkeys off in Intel
Graphics settings if they clash.)

## How each display is controlled

The method is picked automatically for each display: hardware whenever the display
accepts DDC, otherwise software dimming. Software dimming can only darken below the
display's own brightness setting; set the TV/monitor itself to full brightness to get
the whole range.

## Building from source

Both downloads at once (needs Swift and the .NET SDK): `./release.sh` → `release/`.

### macOS

Needs macOS 13+ and Xcode or the Command Line Tools.

```bash
cd macos && ./build.sh          # builds build/BrightBar.app
open build/BrightBar.app
```

Move `BrightBar.app` to /Applications before turning on "Launch at login".
Command line: `BrightBar.app/Contents/MacOS/BrightBar --list | --set <n|all> <0-100> | --ddc <n> <0-100>`.

### Windows

Runs on Windows 10 and 11 with nothing to install (.NET Framework 4.8 is built in).
To build it you need the .NET SDK (on Windows, macOS or Linux):

```bash
cd windows && dotnet publish -c Release -o dist   # produces dist/BrightBar.exe
```

Run `BrightBar.exe`; the sun icon appears in the tray (it may be under the ^ overflow
arrow at first; drag it onto the taskbar to keep it visible). Left-click for the
sliders, right-click for Rescan / Launch at login / Quit.
Command line: `BrightBar.exe --list` and `BrightBar.exe --set <n|all> <0-100>`.

## License

MIT. See [LICENSE](LICENSE).
