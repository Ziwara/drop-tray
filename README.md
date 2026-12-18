# DropTray

**A simple way to move files between your phone and PC. Because apparently, that's still a problem.**

DropTray is a lightweight Windows utility for transferring files and clipboard contents between your PC and iOS/Android devices over local Wi-Fi.

It runs a temporary local web server, generates a QR code, and lets your phone connect through its browser. No apps, accounts, cables, or cloud storage involved.

## Features

- **QR Pairing:** Scan the QR code using your phone's camera. No installation required.
- **Phone to PC:** Upload multiple files, photos, and videos directly to your computer.
- **PC to Phone:** Drag and drop files onto DropTray for easy downloading.
- **Clipboard Sync:** Send text, URLs, and other snippets between devices.
- **Large File Transfers:** Stream uploads directly to disk instead of loading entire files into RAM.
- **Mobile Support:** Works with iOS Safari and Android Chrome.
- **Session Security:** Random session tokens prevent other devices on the network from accessing your transfers.

## How It Works

1. Launch DropTray on your Windows PC.
2. A local HTTP server starts and generates a QR code.
3. Scan the QR code with your phone.
4. Open the web interface.
5. Start transferring files.

Both devices just need to be connected to the same Wi-Fi network.

## Technical Details

Some things that were surprisingly annoying to get right:

- **IP Detection:** Uses UDP routing probes to identify the active LAN IPv4 address, avoiding virtual adapters and VPN interfaces.
- **File Streaming:** Incoming uploads are streamed directly to disk to keep memory usage low, even with multi-gigabyte files.
- **Mobile Browsers:** Uses local HTTP instead of self-signed HTTPS certificates to avoid browser security warnings.
- **File Downloads:** Uses `Content-Disposition: attachment` for cleaner downloads on mobile browsers.
- **Firewall:** Handles Windows Defender Firewall configuration to allow local network connections.

## Tech Stack

| Component | Technology |
|---|---|
| Backend | Rust / C# .NET 8 / Python |
| Desktop UI | Native Windows UI |
| Frontend | HTML, CSS, Vanilla JavaScript |
| Communication | Local HTTP |
| Pairing | Dynamic QR codes |

*Stack depends on the final implementation.*

## Requirements

- Windows PC
- iOS or Android device
- Shared Wi-Fi network
- Modern mobile browser

Internet access is not required.

## Project Status

Currently in development.

---

No cloud storage. No subscriptions. No sending files to yourself through Messenger.

Just your devices doing what they should've been doing in the first place.

```text
 ____  ____   ___  ____ _____ ____      _    __   __
|  _ \|  _ \ / _ \|  _ |_   _|  _ \    / \   \ \ / /
| | | | |_) | | | | |_) || | | |_) |  / _ \   \ V /
| |_| |  _ <| |_| |  __/ | | |  _ <  / ___ \   | |
|____/|_| \_\\___/|_|    |_| |_| \_\/_/   \_\  |_|
```

