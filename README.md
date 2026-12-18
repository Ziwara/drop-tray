# DropTray

**A simple way to move files between your phone and PC. Because apparently, that's still a problem.**

DropTray is a lightweight Windows utility for transferring files and clipboard contents between your PC and iOS/Android devices over local Wi-Fi or a shared hotspot.

It runs a local Kestrel server (`:5055`), generates a QR code, and lets your phone connect through its browser. No apps, accounts, cables, or cloud storage involved.

## Features

- **QR Pairing:** Scan the QR code using your phone's camera. No installation required.
- **Phone to PC:** Upload multiple files, photos, and videos directly to your computer.
- **PC to Phone:** Drag and drop files into DropTray's outbox (or stage in the background) for browser downloads.
- **Clipboard Sync:** Send text, URLs, and snippets between devices.
- **Large File Transfers:** Stream uploads to disk and use async chunked staging so multi-GB files (20 GB+) don't lock up the UI.
- **Tabbed Tray UI:** Switch between `QR LINK` and `TRANSFERS` (live progress, history, `OUTBOX` / `RECEIVED` shortcuts) with `1X` / `1.3X` scaling.
- **Session Security:** Token-gated routes, QR reset/rotation, and live `/ping` heartbeat feedback when a link is revoked or unreachable.
- **Single-Instance Guard:** Uses a named `Local\DropTray_SingleInstance_5055` mutex so duplicate launches don't collide on port `5055`.

## How It Works

1. Launch DropTray on your Windows PC.
2. A local HTTP server starts on port `5055` and opens the QR window (also accessible from the system tray).
3. Scan the QR code with your phone.
4. Open the web interface.
5. Transfer files or sync clipboard text.

Both devices just need to be on the same LAN or hotspot subnet.

## Technical Details

Some things that were surprisingly annoying to get right:

- **IP Detection:** Uses UDP routing probes to pick the active LAN IPv4 address, avoiding virtual adapters and VPN interfaces.
- **File Streaming:** Multipart uploads stream directly to disk with throttled progress reporting instead of buffering whole files in RAM.
- **Mobile Browsers:** Uses local HTTP instead of self-signed HTTPS certificates to avoid browser security warnings.
- **File Downloads:** Uses `Content-Disposition: attachment` with range support for cleaner mobile downloads.
- **Connection State:** Client-side `/ping` polling surfaces disconnects and `404` token rotations instead of failing silently.
- **Hotspots & Firewall:** Switching to a hotspot can flip Windows to a `Public` firewall profile or hit AP isolation—allow port `5055` if connections time out.

## Tech Stack

| Component | Technology |
|---|---|
| Backend | C# / .NET 10 (Kestrel, port `5055`) |
| Desktop UI | Windows Forms (WinForms), `QRCoder`, embedded `DePixelKlein` |
| Frontend | HTML, CSS, Vanilla JavaScript |
| Communication | Local HTTP |
| Pairing | Dynamic token-gated QR codes |

## Building from Source

```bash
git clone https://github.com/Ziwara/drop-tray.git
cd drop-tray
dotnet build -c Release
