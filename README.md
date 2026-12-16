# USB Speed Watch

USB Speed Watch is a tiny Windows tray app that shows the real USB link speed whenever you plug in a storage drive and warns you if it connects slower than it should. Hover over the tray icon for a quick list, double-click it to see every connected USB device, or right-click a flaky drive to have Windows retry the port automatically until it hits your target speed. Grab `UsbSpeedWatch.exe` from the [Releases page](../../releases/latest) (Windows 10/11 64-bit, nothing to install), or build it yourself with `powershell -ExecutionPolicy Bypass -File build.ps1`.

![The USB Speed Watch window showing connected USB drives and their current link speeds](docs/images/viewer.png)

![A notification card showing a drive connected at 5 Gbps SuperSpeed](docs/images/popup.png)

![The green USB Speed Watch icon next to the clock](docs/images/tray-icon.png)

![The hover flyout showing connected USB devices and their speeds](docs/images/tray-flyout.png)

![Right-clicking a USB storage drive to choose an auto-reconnect target speed](docs/images/auto-reconnect-menu.png)
