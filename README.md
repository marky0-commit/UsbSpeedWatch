# USB Speed Watch

USB Speed Watch sits in your Windows system tray, tells you the actual USB link speed every time you plug in a storage drive, and warns you when a drive connects slower than it should.

![The USB Speed Watch window showing connected USB storage and other USB devices with their negotiated link speeds](docs/images/viewer.png)

## Use it when

- A USB 3 drive feels painfully slow and you want to know whether it negotiated 5 Gbps, 480 Mbps, or 12 Mbps.
- A flaky port, worn cable, or USB hub makes the same flash drive come up fast one day and slow the next.
- You want a quick warning the moment a drive links below its best recorded speed, so you can replug it before starting a long copy.
- You have a drive that routinely needs one or two replugs to negotiate SuperSpeed and want Windows to power-cycle its port automatically until it hits your target speed.

Windows does not show the negotiated USB link speed anywhere in File Explorer or Settings. A drive that should run at 5 Gbps or 480 Mbps can quietly fall back to 12 Mbps because of a bad contact, a charge-only cable, or a glitchy first enumeration.

## What you need

- Windows 10 or Windows 11 (64-bit).
- Nothing else to install. It uses the .NET Framework 4.8 that ships with Windows.
- An administrator account only if you turn on per-drive auto-reconnect. Normal speed monitoring needs no administrator rights.

## Download

Get `UsbSpeedWatch.exe` (or the zip containing the exe, README, and license) from the [Releases page](../../releases/latest).

## Steps

### 1. Start USB Speed Watch

Double-click `UsbSpeedWatch.exe`. No window opens on startup. A small circular icon appears in your system tray next to the clock, and the app stays quiet in the background at about 0% CPU until a USB device arrives or leaves.

### 2. Plug in a USB storage drive

Plug in any USB flash drive, SSD, or hard drive. A notification card pops up in the bottom-right corner for 9 seconds with the negotiated link speed, speed class, raw signaling rate, and a verdict.

![A USB Speed Watch notification card showing a drive connected at 5 Gbps SuperSpeed](docs/images/popup.png)

Hover over the card to keep it open while you read it, or click anywhere on it to close it. Only USB storage drives trigger popups. Keyboards, mice, webcams, and printers stay quiet.

### 3. Check your connected devices

- **Hover over the tray icon** for a quick flyout showing your connected USB storage drives and their current link speeds. Move the mouse away to dismiss it, or click the flyout to open the full list.
- **Double-click the tray icon** (or right-click it and pick **Show connected devices**) to open the full window. Devices are grouped into **USB storage** and **Other USB devices**, with each drive's link speed, speed class, best speed ever seen, and auto-retry setting.

### 4. Turn on auto-reconnect for a flaky drive (optional)

If a specific drive often links slower than it should, right-click that storage drive in the device list and choose a target:

- **Reconnect until 480 Mbps / 5 Gbps / 10 Gbps+** to power-cycle that drive's USB port automatically whenever it connects below your target, up to 6 tries per plug.
- **Stop reconnecting** to go back to reporting only.

Auto-reconnect needs administrator rights because Windows only allows port power-cycles from an elevated process. The first time you pick a target, USB Speed Watch asks once for permission, copies itself into `%ProgramFiles%\UsbSpeedWatch\`, creates a logon scheduled task (highest privileges, no UAC prompt later, allowed on battery with no timeout), removes any old Run-key entry, and restarts elevated. If you cancel the prompt, nothing changes and the drive is only reported.

Auto-reconnect requires a drive with a hardware serial number. Before resetting a port, USB Speed Watch asks Windows to flush and safely prepare the drive; if files are open or the drive is a system volume, the reset is skipped.

## What the colors mean

Both the tray icon and the dots in the device list follow the same colors:

| Color | Meaning |
| --- | --- |
| Green | SuperSpeed (5 Gbps) or SuperSpeed+ (10 Gbps+) |
| Blue | Normal USB 2 High Speed (480 Mbps) |
| Orange | Slow (USB 1.x), USB 3 drive stuck on USB 2, or slower than that drive's best recorded speed |
| Grey | No storage drive seen yet |

## Tray menu

Right-click the tray icon for quick actions:

| Item | What it does |
| --- | --- |
| **Show connected devices** | Opens the device list window |
| **Rescan now** | Scans all USB hubs immediately and opens the list |
| **Pause notifications** | Silences popups while keeping background scanning active |
| **Start with Windows** | Toggles autostart (`HKCU\...\Run` when standard, logon task when elevated) |
| **Exit** | Closes the tray app |

## If something goes wrong

- **A drive shows up as "Other USB devices" on its first plug:** Windows may still be finishing driver installation. Follow-up scans at 5 s and 8 s pick it up once the storage driver binds and notify you then.
- **Auto-reconnect says the drive is in use:** Close any open files or Explorer windows on that drive. Windows vetoed the safe flush to protect your data.
- **Auto-reconnect gives up after 6 tries:** Some enclosures and hubs ignore software port resets and keep whatever speed they first picked. Unplug the drive and try a different cable or a USB 3 port directly on the PC.
- **You want a log of scans and events:** Launch the app with `USBSPEEDWATCH_DEBUG=1` set in your environment. Debug and error lines go to `%LOCALAPPDATA%\UsbSpeedWatch\error.log`.

---

## For technicians and developers

### How it works

USB Speed Watch queries every USB root and external hub directly using `IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX` and `IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX_V2`, the same way Microsoft's USBView does. That returns the real negotiated speed, SuperSpeed/SuperSpeed+ capability flags, and USB device descriptors without WMI or polling.

Storage drives are matched against `HKLM\SYSTEM\CurrentControlSet\Enum\USB` (`USBSTOR` and `UASPStor` services) and `USBSTOR` friendly names, scoped only to currently connected VID/PIDs and serials. Device arrivals and removals are driven by `WM_DEVICECHANGE` and `RegisterDeviceNotification`. After an arrival, the app scans at ~2 s, ~5 s, and ~8 s because USB 3 drives often enumerate at 480 Mbps first and then step up to SuperSpeed.

Auto-reconnect verifies the live VID, PID, and serial on the target port, resolves the exact device node via `IOCTL_USB_GET_NODE_CONNECTION_DRIVERKEY_NAME` and `SPDRP_DRIVER`, calls `CM_Query_And_Remove_SubTreeW` (`CM_REMOVE_UI_NOT_OK`) to flush caches and veto open handles, and then issues `IOCTL_USB_HUB_CYCLE_PORT` (falling back to non-persistent `DICS_PROPCHANGE` with `CM_Setup_DevNode` recovery). Attempts are spaced 8 to 12 seconds apart on a 4-second verification timer that runs only while a retry is active, capped at 6 tries.

### Files and data

Repository layout:

```text
UsbSpeedWatch/
  UsbSpeedWatch.exe   compiled single-file app (~65 KB, ignored by git)
  UsbSpeedWatch.cs    complete C# source
  build.ps1           builds with Windows' built-in .NET 4.8 csc.exe
  docs/images/        README screenshots
  README.md           this file
```

Per-user data is stored in `%LOCALAPPDATA%\UsbSpeedWatch\`:

| File | Purpose |
| --- | --- |
| `devices.txt` | Best link speed ever seen per drive |
| `targets.txt` | Drives you enabled auto-reconnect on, and their target speed |
| `last-scan.txt` | Written only when running with `-dump` |
| `error.log` | Written only on errors, or when `USBSPEEDWATCH_DEBUG=1` |

### Command line

```text
UsbSpeedWatch.exe            run in the system tray (normal)
UsbSpeedWatch.exe -view      run and open the device list window
UsbSpeedWatch.exe -test      show one sample notification card, then exit
UsbSpeedWatch.exe -dump      scan once, update devices.txt, write last-scan.txt, exit
USBSPEEDWATCH_DEBUG=1        log device-change events and scans to error.log
```

### Rebuild from source

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Uses `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` with `/target:winexe /platform:x64 /optimize+ /warn:4`. No Visual Studio, no .NET SDK, and no NuGet packages needed. If elevated autostart is enabled, toggle **Start with Windows** off and back on from the new build (or copy `UsbSpeedWatch.exe` to `%ProgramFiles%\UsbSpeedWatch\`) so the logon task runs the updated binary.

### Uninstall

1. Right-click the tray icon, turn off **Start with Windows**, then click **Exit**.
2. If a scheduled task remains, remove it from an administrator prompt: `schtasks /Delete /TN UsbSpeedWatch /F`.
3. Delete the `UsbSpeedWatch` folder (and `%ProgramFiles%\UsbSpeedWatch` if elevated autostart was enabled).
4. Delete `%LOCALAPPDATA%\UsbSpeedWatch`.

### Limits

- Reports the negotiated **link speed**, not a disk benchmark. A 480 Mbps link is ~60 MB/s raw signaling rate (real file-copy throughput is lower due to protocol overhead).
- SuperSpeed reports `5 Gbps` for USB 3 Gen 1 and `10 Gbps+` for SuperSpeed+ (Gen 2 and above). USB 3.2 Gen 2x2 (20 Gbps) is not distinguished separately.
- Auto-reconnect requires a drive with a hardware serial number and an elevated instance running under the same user account.
