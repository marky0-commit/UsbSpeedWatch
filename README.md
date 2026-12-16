# USB Speed Watch

Tells you, every time you plug in a USB storage device, which link speed it
actually negotiated — and warns when it came up slower than that drive has
managed before.

Tray app. No window on startup. Event-driven, so it idles at ~0% CPU.

Measured on this machine: **~24 MB private RAM, ~0.2 s CPU for a whole session.**

## Why this helps

Windows does not show the negotiated link speed anywhere. A drive that should
run at 480 Mbps (High Speed) or 5 Gbps (SuperSpeed) can come up at 12 Mbps
(Full Speed) because of a bad port, a charge-only cable, a flaky hub, or a
glitchy first enumeration. That is the "sometimes it is under 10 Mbps" feeling.

When a drive arrives slow, the popup says so, and you unplug it and plug it
back in — or use another port — until it negotiates properly.

## Use

- Plug in a USB drive. A card pops up bottom-right for 9 seconds with the
  speed, the class, the approximate max throughput, and a verdict.
  Click it to dismiss.
- **Double-click the tray icon** (or right-click → *Show connected devices*)
  for a live list of every USB device, its link speed, and the best speed that
  drive has ever negotiated. The list is split into **USB storage** and
  **Other USB devices**.
- **Right-click a storage device in that list** to auto-reconnect it:
  - *Reconnect until 480 Mbps / 5 Gbps / 10 Gbps* — the app power-cycles the
    drive's USB port after it links slower than that, up to 6 tries per plug,
    until it negotiates the target. The choice is remembered for that drive.
  - *Stop reconnecting* — go back to just reporting the speed.
  A USB 3 device that renegotiates loses itself from Windows for ~3 seconds on
  each attempt. Do not enable it with files open on that drive.
- Tray menu:
  - *Show connected devices* — list window
  - *Rescan now* — refresh immediately
  - *Pause notifications* — silence popups, keep scanning
  - *Start with Windows* — toggle autostart
  - *Exit*

The tray icon color reflects the last storage device: blue = USB 2 High Speed,
green = SuperSpeed, orange = slow or slower than before, grey = nothing yet.

Only storage devices trigger popups. Mice, cameras, keyboards and phones are
listed in the window but stay quiet.

## Auto-reconnect needs administrator rights

Windows only allows a port power-cycle (`IOCTL_USB_HUB_CYCLE_PORT`) or a
device restart (`DICS_PROPCHANGE`) when the caller is elevated. The app does not ask for
admin at every launch:

1. Pick a target speed for a drive in the list.
2. The app asks once for permission.
3. With a single UAC prompt it copies itself to `%ProgramFiles%\UsbSpeedWatch\`,
   creates a logon task (highest privileges, no UAC prompt later, allowed on
   battery with no timeout), removes the old Run-key autostart, and restarts
   elevated.

If you decline, nothing is changed and the drive is only reported.

## Files

    UsbSpeedWatch/
      UsbSpeedWatch.exe   the app (single file, ~66 KB)
      UsbSpeedWatch.cs    source
      build.ps1           rebuild with Windows' built-in compiler
      README.md           this file

Data lives in `%LOCALAPPDATA%\UsbSpeedWatch\`:

- `devices.txt` — best speed ever seen per drive (a few lines)
- `targets.txt` — drives you asked the app to auto-reconnect, and the target
- `last-scan.txt` — written only by `-dump`
- `error.log` — only written on errors, or debug

## How it works

Raw USB hub IOCTLs (`IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX` and
`IOCTL_USB_GET_NODE_CONNECTION_INFORMATION_EX_V2`) are issued
to every hub port, the same way USBView does it. That returns the real
negotiated speed, plus the device descriptor (VID/PID, USB version, strings).
Storage devices are identified from the USB registry tree (`USBSTOR` /
`UASPStor` services), and their model name comes from the `USBSTOR` friendly
name or the descriptor's product string.

Notifications are triggered by `WM_DEVICECHANGE` broadcasts, plus a
`RegisterDeviceNotification` subscription for USB device interfaces, so there is
no polling. After a plug, the app scans at ~2 s and again at ~5 s and ~8 s,
because USB 3 devices typically enumerate at 480 Mbps first and then
re-negotiate to 5 Gbps.

The "slower than before" warning compares against `devices.txt`. A brand-new
drive has no history yet; it learns the best speed the first time that drive is
plugged in at that speed. A USB 3 device that reports USB 3.x capability but
sits at 480 Mbps is flagged immediately, without history.

Auto-reconnect (opt-in per drive with a hardware serial number) first asks
Windows to safely flush and unmount the drive (`CM_Query_And_Remove_SubTreeW`),
skipping the reset if files are open or if it is a system volume. It then tries
the hub's port power-cycle, falling back to a single non-persistent device
restart (`DICS_PROPCHANGE`). Attempts are spaced 8–12 s apart (checked on a
4 s timer only while reconnecting), capped at 6, and stop as soon as the target
is reached.

## Command line

    UsbSpeedWatch.exe            run in tray (normal)
    UsbSpeedWatch.exe -view      run and open the device list
    UsbSpeedWatch.exe -test      show one sample notification, then exit
    UsbSpeedWatch.exe -dump      scan once, update devices.txt and write %LOCALAPPDATA%\UsbSpeedWatch\last-scan.txt, exit
    USBSPEEDWATCH_DEBUG=1        set before launch to log scan/event lines to error.log

## Rebuild

    powershell -ExecutionPolicy Bypass -File build.ps1

Uses `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` (ships with
Windows). No SDK, no NuGet, no runtime install. Requires Windows x64 with
.NET Framework 4.8 (present on Windows 10/11). If elevated autostart is
enabled, toggle *Start with Windows* off and back on from the new build (or
copy `UsbSpeedWatch.exe` into `%ProgramFiles%\UsbSpeedWatch\`) so the logon
task uses the updated binary.

## Uninstall

1. Tray → *Start with Windows* (turn off), then tray → *Exit*.
2. If a task remains, delete it: `schtasks /Delete /TN UsbSpeedWatch /F` from an
   administrator prompt.
3. Delete the `UsbSpeedWatch` folder (and `%ProgramFiles%\UsbSpeedWatch` if
   elevated autostart was enabled).
4. Delete `%LOCALAPPDATA%\UsbSpeedWatch`.

## Limits

- It reports the **link speed**, not a benchmark. A 480 Mbps link is ~60 MB/s
  raw signaling rate (real-world throughput is lower due to protocol overhead);
  a slow drive can still be slow at 480 Mbps.
- SuperSpeed is reported from the negotiated USB protocol flags: 5 Gbps for
  SuperSpeed (Gen 1), `10 Gbps+` for SuperSpeed+ (Gen 2). USB 3.2 Gen 2x2
  (20 Gbps) is not distinguished. A device can link at 5 Gbps and still
  benchmark lower (bridge or drive limit).
- The first-ever plug of a drive may be classified as non-storage until Windows
  finishes installing its driver; follow-up scans detect when it becomes storage
  and notify then.
- Auto-reconnect requires a drive with a hardware serial number and an elevated
  instance running under the same user account. Every attempt drops the drive
  for a few seconds; drives with open files are skipped. Some devices ignore
  resets and stay at the speed they picked, so the app gives up after 6 tries.
- Autostart uses the `HKCU\...\Run` key, or a logon task named `UsbSpeedWatch`
  when running elevated.
