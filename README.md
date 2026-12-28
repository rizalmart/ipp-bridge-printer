# 🖨️ IPP Bridge Printer

**Turn any Windows-connected printer into a modern, driverless network printer—for Windows, Linux, macOS, and Android.**






IPP Bridge Printer is a lightweight, zero-dependency **IPP/1.1 & IPP/2.0** print server written in VB.NET (.NET Framework 4.5). It broadcasts your Windows printer over the local network using **mDNS/DNS-SD** (and optional **WSD / WS-Print**), accepts driverless print jobs (PDF, PWG Raster, Apple URF, PostScript, images, and raw text), and routes them straight to your printer through `winspool.drv` and **Ghostscript**.

No vendor apps on your phone. No hunting for Linux/macOS drivers. Just plug your printer into one Windows PC and print from anywhere on your LAN.

---

## ✨ Key Features

- **Driverless Printing Everywhere:** Works with Windows (**Microsoft IPP Class Driver**), Linux (**CUPS / IPP Everywhere**), macOS (**AirPrint-compatible**), and Android (**Mopria / Default Print Service**).
- **Zero External NuGet Dependencies:** Pure VB.NET targeting .NET Framework 4.5 (builds cleanly in Visual Studio 2012/2013 or via MSBuild).
- **Smart Print Routing (`PrintMode=Auto`):** Automatically picks the best path for PDFs, PostScript, PWG/URF rasters, images, plain text, and raw dot-matrix streams.
- **Silent, Disk-Free Physical Printing:** Streams physical printer jobs through Ghostscript (`gswin64c.exe` / `gswin32c.exe`) in memory—no temporary print files left behind.
- **Live Default-Printer Tracking:** Leave `TargetPrinterName` blank and the bridge automatically follows changes to your Windows default printer and re-advertises the new name on the network.
- **Background & Windows Service Modes:** Run interactively with a console, hide the console window in the background, or register it as a native Windows Service that starts automatically on boot.
- **Live Status & Job Tracking:** Reports printer state, reasons, and job progress back to clients via `winspool.drv`.
- **Optional WSD / WS-Print Endpoint (experimental):** Includes a minimal SOAP 1.2 WS-Print handler (`/wsd/print`) with PostScript driver matching (`1284_CID_MS_PS`).

---

## 🖨️ Supported Printers

| Printer Type | Examples | How Jobs Are Routed |
| :--- | :--- | :--- |
| **Inkjet (Tested)** | Epson L-series, Canon G-series, Brother DCP-T/MFC-T series, etc. | **PDF / PostScript** via Ghostscript (`mswinpr2`), **images / text** via GDI (`PrintDocument`), **PWG/URF raster** decoded in memory |
| **Dot Matrix (Not yet tested)** | Epson `LX-310`, `LQ-310`, `FX-`, `DFX-`, `Generic / Text Only`, Okidata, etc. | **Text** via RAW Epson ESC/P (`draft`/`nlq`, condensed, CR+LF normalization, Form Feed), **raw bytes** passed straight through, **PDF/images** via Ghostscript/GDI |
| **Virtual PDF Printer (Tested)** | Microsoft Print to PDF | Auto-saves PDFs straight to `output_pdfs\` (no interactive Windows *Save As* dialog) |

---

## 🚀 Quick Start (5 Minutes)

### 1. Install Prerequisites
- **Windows** with **.NET Framework 4.5** or newer (built into Windows 8/10/11).
- **[Ghostscript](https://www.ghostscript.com/releases/gsdnld.html)** (`gswin64c.exe` or `gswin32c.exe`) — auto-detected from your app folder, `tools\`, `Program Files\gs\gs*\bin`, or `PATH`.

### 2. Configure `ippserver.ini`
Open `ippserver.ini` next to `IppBridgePrinter.exe`:
- Set `TargetPrinterName` to your exact Windows printer name (or leave it commented out/blank to follow your Windows default printer automatically).
- For monochrome dot-matrix printers (e.g., `EPSON LX-310 ESC/P`), set `ColorSupported=false`.
- Keep `EnableMdns=true` and `EnableWsd=false` for the smoothest driverless setup on Windows 10/11, Linux, macOS, and Android.

### 3. Allow Ports Through Windows Firewall
Run once from an **Administrator** Command Prompt:

```cmd
netsh advfirewall firewall add rule name="IPP Bridge Printer (TCP 631)" dir=in action=allow protocol=TCP localport=631
netsh advfirewall firewall add rule name="IPP Bridge mDNS (UDP 5353)" dir=in action=allow protocol=UDP localport=5353
```

*(Only needed if you set `EnableWsd=true`:)*
```cmd
netsh advfirewall firewall add rule name="IPP Bridge WSD (UDP 3702)" dir=in action=allow protocol=UDP localport=3702
```

### 4. Start the Server
Double-click `IppBridgePrinter.exe` (or run it from Command Prompt). You'll see the advertised name (for example, `Microsoft Print to PDF on MY-PC`), active IP address, and detected Ghostscript path.

---

## 🧭 Run Modes & Windows Service

`IppBridgePrinter.exe` supports three ways to run:

| Mode | Command / Setting | Behavior |
| :--- | :--- | :--- |
| **Interactive Console** *(default)* | Double-click `IppBridgePrinter.exe` or pass `--console` (`-c`) | Shows console logs and accepts live commands (`status`, `printers`, `jobs`, `reload`, `quit`). |
| **Silent Background** | Pass `--background` (`-b`), or set `RunInBackground=true` in `ippserver.ini` | Hides the console window immediately and logs to `ippserver.log`. |
| **Windows Service** | Register with `--install` (Admin) | Runs automatically on boot in the background with no console window and no login required. |

### Register as a Windows Service (Administrator Prompt)
```cmd
IppBridgePrinter.exe --install
sc start IppBridgePrinter
```

To stop and remove the service later:
```cmd
IppBridgePrinter.exe --uninstall
```

> **Tip for Windows Service mode:** Because services run under the `SYSTEM` account (not your personal user profile), set `TargetPrinterName` explicitly in `ippserver.ini` instead of relying on your user account's default printer.

---

## 📱 Connecting from Your Devices

- **Windows 11:** Open *Settings → Bluetooth & devices → Printers & scanners → Add device*.
  - Manual IPP option: choose *Add manually → Add a printer using an IP address or hostname*, set **Device type** to **IPP Device**, and enter `http://<HOST-IP or mDNS HOSTNAME>:631/ipp/print`.
- **Windows 10:** Open *Settings → Devices → Printers & scanners → Add device*.
  - Manual IPP option: choose *Add manually → Add a printer using an IP address or hostname*, set **Device type** to **IPP Device**, and enter `http://<HOST-IP or mDNS HOSTNAME>:631/ipp/print`.
- **Linux (CUPS / IPP Everywhere):** Discovered automatically via mDNS (`_ipp._tcp.local`). Add as a **driverless** IPP printer.
  - NOTE: Select ghostscript driver for old linux distros which doesn't have driverless or ipp-everywhere
- **macOS:** Open *System Settings → Printers & Scanners → Add Printer* and pick the advertised printer.
  - NOTE: Select postscript driver for old macs which doesn't have driverless or ipp-everywhere
- **Android (Default Print Service / Mopria):** Connect your phone to the same LAN/Wi-Fi (with AP isolation disabled) and open *Settings → Connected devices → Connection preferences → Printing → Default Print Service*.

---

## ⌨️ Console Commands

When running in interactive console mode:

| Command | Description |
| :--- | :--- |
| `status` | Show active printer, advertised name, default-tracking status, IPP state, and queued jobs |
| `printers` | List all installed Windows printers |
| `jobs` | Show the 20 most recent print jobs and their states |
| `reload` | Reload `ippserver.ini` and re-advertise on mDNS/WSD immediately |
| `quit` | Gracefully send mDNS/WSD goodbye packets and stop the server |

---

## 🛠️ Building from Source

Open `IppServerVbNet45.sln` in Visual Studio (2012/2013 or newer), or build from the command line:

```cmd
msbuild IppServerBridge.vbproj /p:Configuration=Release
```

The compiled executable (`IppBridgePrinter.exe`) and `ippserver.ini` are written to `bin\Release\`.

---

## ⚙️ Key `ippserver.ini` Options

| Section | Setting | Default | Notes |
| :--- | :--- | :--- | :--- |
| `[Server]` | `Port` | `631` | Standard IPP port (`8631` if `631` is already taken) |
| `[Server]` | `RunInBackground` | `false` | Hide console window on launch (override with `--console`) |
| `[Printer]` | `TargetPrinterName` | *(blank)* | Exact Windows printer name; leave blank to follow Windows default |
| `[Printer]` | `DisplayName` | `{printer} on {host}` | Friendly name shown to IPP clients |
| `[Rendering]` | `PrintMode` | `Auto` | `Auto`, `DotMatrix`, `Gdi`, or `Raw` |
| `[Rendering]` | `AllowTempFileForGhostscript` | `false` | Keep physical printer jobs in memory (`true` writes temp PDFs) |
| `[Rendering]` | `AutoSaveForMicrosoftPdf` | `true` | Auto-save jobs to `output_pdfs\` when targeting Microsoft Print to PDF |
| `[Discovery]` | `EnableMdns` | `true` | Advertise `_ipp._tcp.local` (plus `_universal._sub._ipp._tcp.local`) |
| `[Discovery]` | `EnableWsd` | `false` | Optional WS-Discovery + WS-Print SOAP endpoint at `/wsd/print` |
| `[Logging]` | `LogLevel` | `DEBUG` | `DEBUG`, `INFO`, `WARN`, or `ERROR` |

---

## 🔧 Troubleshooting

- **Windows says "Driver is unavailable":** Make sure `EnableWsd=false` in `ippserver.ini`, remove the old failed printer entry, restart **Print Spooler**, and re-add. Windows will then use the built-in **Microsoft IPP Class Driver** via mDNS.
- **Linux `driverless` can't resolve `.local` (e.g., Slackware):** In `/etc/nsswitch.conf`, make sure `mdns4_minimal [NOTFOUND=return]` appears **before** `dns`:
  ```text
  hosts: files mdns4_minimal [NOTFOUND=return] dns mdns4
  ```
- **PDF jobs fail on physical printers:** Install Ghostscript or set `PdfPrintTool` in `ippserver.ini` to the full path of `gswin64c.exe` / `gswin32c.exe`.
- **Service starts, but nothing appears in `ippserver.log`:** Relative `LogFile` paths automatically resolve next to `IppBridgePrinter.exe`. Check `ippserver.log` in the app folder and verify port `631` isn't already held by another process (`netstat -ano | findstr :631`).
- **Status page:** Open `http://<HOST-IP>:631/` in any browser on your network to verify the server is alive and see its current status.

---

## 📁 Project Structure

| File | Purpose |
| :--- | :--- |
| `Program.vb` | Entry point, CLI flags, console loop, default-printer watcher, and graceful shutdown |
| `IppBridgeService.vb` | Windows Service (`ServiceBase`) wrapper and `sc.exe` install/uninstall helpers |
| `IppHttpServer.vb` | HTTP/1.1 keep-alive server handling `/ipp/print`, `/wsd/device`, `/wsd/print`, and `/status` |
| `IppProtocol.vb` | Zero-dependency IPP/1.1 & IPP/2.0 binary parser and writer (including RFC 8010 collections) |
| `MdnsResponder.vb` | Built-in mDNS/DNS-SD broadcaster (`_ipp._tcp.local` & `_universal._sub._ipp._tcp.local`) |
| `WsdResponder.vb` | Optional WS-Discovery multicast responder and WS-Transfer metadata endpoint |
| `WsPrintHandler.vb` | Optional minimal WS-Print SOAP 1.2 handler (`1284_CID_MS_PS` / PostScript) |
| `PwgUrfDecoder.vb` | Pure VB.NET in-memory decoder for PWG Raster (`RaS2`) and Apple Raster (`UNIRAST`) |
| `PrintDispatcher.vb` | Smart routing to Ghostscript, GDI `PrintDocument`, or RAW ESC/P |
| `WinSpooler.vb` | P/Invoke `winspool.drv` wrapper for printer status, enumeration, and RAW printing |
| `JobManager.vb` | Thread-safe job lifecycle tracking and Windows Spooler status sync |
| `IniConfig.vb` | Zero-dependency INI parser and default `ippserver.ini` generator |
| `Logger.vb` | Thread-safe console and file logger |
