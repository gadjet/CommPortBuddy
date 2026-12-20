
| <img width="128" height="128" alt="image" src="https://github.com/user-attachments/assets/74477e66-1dba-422b-93d3-0c3ae3888194" />  | **ComPort Buddy** |
| ------- | -------- |


A lightweight native Windows 11 desktop widget (C# / WPF) that monitors active USB & serial COM ports in real time—designed for makers working with ESP32, Arduino, RP2040, STM32, and USB-UART adapters.
<img width="647" height="269" alt="image" src="https://github.com/user-attachments/assets/09a17a20-83a1-4836-b900-1bf42b2c2c70" />

## Features

- **Real-Time USB Plug/Unplug Detection**: Hooks Windows `WM_DEVICECHANGE` hardware notifications and `SetupAPI` for instant detection with zero external dependencies.
- **Smart Microcontroller & Chip Identification**: Recognizes common USB `VID:PID` signatures (Espressif ESP32 native USB JTAG/CDC, Silicon Labs CP210x, QinHeng CH340/CH9102/CH343, FTDI, Raspberry Pi Pico/RP2040, Arduino, Adafruit, SparkFun, Teensy, ST-LINK, J-Link) even when Windows labels them generically as *"USB Serial Device"*.
- **Desktop-Pinned Mode & Always-on-Top Toggle**:
  - **Pinned to Desktop (Default)**: Sits behind normal application windows like a desktop gadget, stays out of `Alt+Tab`, and remains visible when pressing `Win + D` (*Show Desktop*).
  - **Always on Top (`📌`)**: One click floats the widget above your IDE (VS Code, PlatformIO, Arduino IDE).
- **New-Port Highlight & Corner Toast**: Newly plugged-in boards glow emerald with a `NEW` badge and pop up a clickable Windows 11 dark-glass corner toast notification (`🔔` toggleable).
- **Custom Board Nicknames (`✎`)**: Give specific boards persistent nicknames (e.g., `"Weather ESP32-S3"` or `"CYD Display"`). When a board exposes a unique USB serial/MAC address, its nickname follows the board across any USB port.
- **Safe Busy / In-Use Detection**: Checks kernel handle exclusivity (`READY` vs `IN USE` vs `MONITOR`) without opening a serial data stream or pulsing `DTR`/`RTS` (won't reset ESP32/Arduino boards or stall Bluetooth RFCOMM links).
- **Built-in Smart-Yield Serial Monitor (`>_`)**:
- <img width="1117" height="726" alt="image" src="https://github.com/user-attachments/assets/d26131b4-b72b-4dff-9c7e-26361afeb648" />

  - Click **`>_`** on any port card (or right-click → *Open Smart Serial Monitor…*) to view live serial output without pulsing `DTR`/`RTS` on connect.
  - **`📌 Keep Open` (Default)**: Streams continuously in the background while working in other windows, and automatically yields if a firmware uploader (`esptool`, `avrdude`, `bossac`, `openocd`, `picotool`) launches, auto-reconnecting once flashing finishes.
  - **`⚡ Yield on Unfocus`**: Streams while the terminal is focused and **immediately releases the COM port** the moment you click away into Arduino IDE, VS Code, or another app—guaranteeing zero port conflicts when uploading firmware. Click back on the terminal to resume automatically.
  - Includes per-board remembered baud rates (`9600`–`2000000`, default `115200`), millisecond timestamps (`🕒`), ANSI log cleaning for ESP-IDF, command sending with Up/Down history, `DTR`/`RTS` toggles, and a **`⟳ Reset`** pulse button.
- **Decluttered View**: Separates **USB Serial Devices** from **System & Bluetooth Ports** (collapsible drawer).
- **1-Click Clipboard Copy**: Click any port card (or toast / system tray item) to copy `COMx` straight to your clipboard.

## Running & Publishing

Run the prebuilt standalone executable in `Publish\ComPortBuddy.exe`, or build from source with the .NET 10 SDK:

```powershell
# Run directly during development
dotnet run -c Release

# Publish a compact single-file executable into .\Publish\ComPortBuddy.exe
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o .\Publish
```

## Settings & Saved Nicknames

Settings, window position, opacity, and board nicknames are saved automatically to:
`%LocalAppData%\ComPortBuddy\settings.json` (accessible anytime via **⚙ → Open Saved Nicknames (JSON)**).
