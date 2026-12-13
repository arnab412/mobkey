<div align="center">

<img src="web/icon.svg" alt="MobKey Logo" width="92" height="92" />

# MobKey

**Turn your Android phone into a low-latency encrypted wireless touchpad, mouse, and multifunction PC keyboard for Windows — over Wi-Fi or Bluetooth — inside a single portable `MobKey.exe`.**

[![Release](https://img.shields.io/github/v/release/arnab412/mobkey?style=for-the-badge&color=38bdf8&label=Download%20MobKey.exe)](https://github.com/arnab412/mobkey/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011-0284c7?style=for-the-badge&logo=windows)](https://github.com/arnab412/mobkey)
[![Mobile](https://img.shields.io/badge/Mobile-Android%20PWA-10b981?style=for-the-badge&logo=android)](https://github.com/arnab412/mobkey)
[![Zero Dependencies](https://img.shields.io/badge/Runtime%20Dependencies-Zero%20(Single%20EXE)-0ea5e9?style=for-the-badge)](https://github.com/arnab412/mobkey/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-fbbf24?style=for-the-badge)](LICENSE)

*Use your smartphone as a wireless Windows trackpad & remote keyboard without installing Node.js, Python, bloatware, or third-party phone store apps.*

</div>

---

## Why MobKey?

Most remote-mouse apps require proprietary mobile apps, background ad-ware services, cloud relays, or separate desktop runtimes. **MobKey** compiles everything into a **single portable Windows executable (`MobKey.exe`)** powered by Windows built-in `.NET Framework 4.x`, embedded TLS/WebSocket servers, and an offline-capable **Progressive Web App (PWA)** served directly to your phone's browser.

- **Zero External Dependencies**: Just download and run `MobKey.exe` — no Node.js, Python, or installer required.
- **Wi-Fi + Bluetooth Dual Transport**: Connects over **Wi-Fi (`wss://`)**, **Bluetooth Tethering / PAN (`wss://`)** on every PC Bluetooth adapter, or **Direct Web Bluetooth (BLE GATT)** on peripheral-capable adapters.
- **Silk-Smooth Sub-Frame Cursor Movement**: Uses client-side coalesced touch sampling, adaptive One-Euro velocity filtering, inertial two-finger scrolling, and a dedicated high-resolution Windows pointer pacer thread (`timeBeginPeriod(1)` + `SendInput`).
- **One-Handed Mobile Ergonomics**: Places the **Keyboard & Multifunction Deck at the top** and the **Touchpad + Left/Mid/Right click bar at the bottom** under your thumb (with adaptive side-by-side landscape layout for wide screens).
- **PIN Security + Trusted Device Auto-Connect**: Protected by a cryptographically random 6-digit PIN (`5` wrong attempts = `30s` lockout) with optional encrypted device trust tokens so your own phone reconnects automatically without re-entering a PIN every session.

---

## Key Features

### Wireless Touchpad & Gestures
| Gesture / Control | PC Action |
|---|---|
| **1-Finger Drag** | Smooth cursor movement with adjustable sensitivity, nonlinear acceleration, and smoothing (`0%–100%`) |
| **1-Finger Tap** | Left click (also supports `Ctrl+Tap`, `Shift+Tap`, `Alt+Tap`) |
| **2-Finger Tap** | Right click |
| **Double-Tap, Hold & Drag** | Click-and-drag window move / text selection (supports `Shift+Drag`) |
| **2-Finger Drag** | Smooth vertical & horizontal scroll with toggleable **Natural Scroll** and **Inertial Momentum** |
| **2-Finger Pinch** (or `Ctrl` + Scroll) | Zoom (`Ctrl + Mouse Wheel`) |
| **Left / Mid / Right Buttons** | Tactile bottom mouse buttons with hold and modifier support |

### Tactile Keyboard & Multifunction Panels
- **Sticky PC Modifiers (`Ctrl`, `Alt`, `Shift`, `Win`) + System Bar (`Esc`, `Tab`, `Del`)**:
  - Single tap arms once (blue LED); double-tap or long-press locks continuously (green LED).
  - Works seamlessly across virtual keys, Android IME soft-keyboard shortcuts (`Ctrl+C`, `Ctrl+V`, `Ctrl+A`, `Shift+Letter`), touchpad clicks, and mouse buttons.
- **Mobile Keyboard Input Strip**: Type directly using your phone's native keyboard (swipe typing, autocorrect, emojis, and Unicode via Windows `KEYEVENTF_UNICODE`).
- **4 Uniform Scroll-Free Sub-Views**:
  - **`Nav`**: Navigation cluster (`Home`, `End`, `PgUp`, `PgDn`, `Ins`, `PrtSc`, `Start`, `Menu`, `Space`) + Arrow D-pad.
  - **`Multi`**: Organized side-by-side **Media & Audio** (`Mute`, `Vol-`, `Vol+`, `Prev`, `Play`, `Next`, `Stop`), **Windows & Browser** (`Tasks`, `Desk`, `AltTab`, `Snip`, `Back`, `Home`, `Fwd`), and **Editing & Action** (`Undo`, `Cut`, `Copy`, `Paste`, `All`, `Alt+F4`).
  - **`F1–F12`**: Full `F1`–`F12` function key deck.
  - **`123`**: Side-by-side 4-row numeric keypad (`0–9`, `.`, `/`, `*`, `-`, `+`, `Num`, `⌫`, `Enter`).

### Security & Offline PWA Experience
- **Encrypted `HTTPS / WSS` (`TLS 1.2`)**: Automatic local Root CA generation (`mobkey-ca.crt`) and dynamic SAN leaf certificates (`server.pfx`) stored in `%LocalAppData%\MobKey\certs\`.
- **Trusted Devices (`trusted-devices.json`)**: SHA-256 hashed 16-byte trust tokens allow paired phones to auto-connect PIN-free, with 1-click **Forget** / **Forget All** revocation from the PC tray app.
- **Home Screen Shortcut & Offline Cache**: Service Worker (`web/sw.js`) caches the entire UI on your phone so MobKey launches from your Android Home Screen and works over Bluetooth even with Wi-Fi turned off.

---

## Quick Start (Windows 10 / 11 + Android)

### 1. Download & Run
1. Download **`MobKey.exe`** from the [**Latest Release**](https://github.com/arnab412/mobkey/releases/latest) page (or build it yourself with `build.ps1`).
2. Double-click **`MobKey.exe`**. When Windows Defender Firewall prompts, allow access on **Private and Public** networks (or click **Allow (Admin)** inside MobKey if Public firewall blocks incoming phone traffic).
3. The **MobKey** window opens and minimizes cleanly to the Windows System Tray, showing your **6-digit PIN**, **QR codes**, active **Wi-Fi / Bluetooth PAN** IPs, and **Trusted** devices.

### 2. First-Time Android Trust Setup (Once per PC)
1. Ensure your Android phone and Windows PC are on the same Wi-Fi network (or mobile hotspot).
2. In MobKey on Windows, select the **`1. Install Cert (1st Time)`** QR tab and scan it with your phone (or open `http://<pc-ip>:8440/setup`).
3. Tap **`Download MobKey Root CA (/ca.crt)`**.
4. Open Android **Settings → Security & privacy → More security settings → Encryption & credentials → Install a certificate → CA certificate** (on Samsung: *Other security settings → Install from device storage → CA certificate*), tap **Install anyway**, and choose `mobkey-ca.crt`.
5. Force-close and reopen **Chrome**, then scan **`2. Connect App (HTTPS)`** (`https://<pc-ip>:8443/`).

### 3. Connect & Pin to Home Screen
1. Enter the **6-digit PIN** shown on your PC (leave **Trust this device** checked to skip PINs on future reconnects).
2. To add a shortcut to your Android launcher, tap the **Install / Shortcut icon** in MobKey's top bar, or open Chrome's **`⋮` menu → Add to home screen → Create shortcut**.

---

## Bluetooth Connection Modes

| Mode | Adapter Requirement | How to Connect |
|---|---|---|
| **Bluetooth PAN (`wss://`)** | Works on **ALL** Windows Bluetooth adapters | Pair phone & PC → Enable **Bluetooth tethering** on Android → On Windows right-click Bluetooth tray icon → **Join a Personal Area Network → Access point** → Select the `Bluetooth PAN` IP in MobKey. |
| **Direct Web Bluetooth (`BLE GATT`)** | Requires Windows adapter with **BLE Peripheral** role | Turn on Bluetooth on both devices → In MobKey select **Bluetooth (BLE)** → Pair with your PC (`7d2e0001-8a4c-4f1b-9c3a-5e7f1a2b3c4d`). |

---

## Build From Source (Zero External Tools)

MobKey compiles directly using Windows built-in C# compiler (`csc.exe` from `.NET Framework 4.x`) with zero NuGet packages or third-party SDKs:

```powershell
# Build standalone MobKey.exe (embeds companion/*.cs, mobkey.ico, and all web/ assets)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

# Run headless diagnostics (crypto, certs, PIN lockout, trust tokens, pointer pacer, key combos, HTTP/WSS)
.\MobKey.exe --self-test
```

Or double-click `Start-MobKey.bat` (`Start-MobKey.bat --rebuild` to force recompile).

---

## Project Architecture

```text
mobkey/
├── build.ps1                 # Single-EXE compiler script (Framework64 csc.exe + embedded web/ assets)
├── Start-MobKey.bat          # Optional build-and-launch helper
├── companion/                # Native Windows C# (.NET 4.8 WinForms + WinRT BLE) source
│   ├── Program.cs            # Entrypoint & --self-test verification suite
│   ├── LocalWebServer.cs     # Embedded HTTPS (:8443), RFC 6455 WSS, & HTTP CA setup (:8440)
│   ├── InputInjector.cs      # Sub-frame pointer pacer thread & Windows SendInput wrapper
│   ├── Security.cs           # 6-digit CSPRNG PIN, 5-attempt lockout, & SHA-256 trust tokens
│   ├── CertManager.cs        # Local Root CA, SAN leaf TLS certificates, & Firewall diagnostics
│   ├── BleGattServer.cs      # Optional Windows WinRT BLE GATT Peripheral transport
│   ├── StatusForm.cs         # QR setup UI, live client monitor, & Trusted Device manager
│   ├── TrayAppContext.cs     # System tray menu & network IP monitor
│   ├── QrCode.cs             # Self-contained QR matrix renderer
│   └── mobkey.ico            # Multi-resolution application icon
├── web/                      # Zero-dependency dark OLED mobile PWA (embedded inside MobKey.exe)
│   ├── index.html            # Ergonomic top-keyboard / bottom-touchpad UI
│   ├── setup.html            # Guided Android CA setup & shortcut instructions
│   ├── manifest.webmanifest  # Standalone PWA manifest & launcher icons
│   ├── sw.js                 # Offline-first Service Worker cache
│   ├── css/app.css           # Tactile 3D keycap styles & adaptive portrait/landscape layout
│   └── js/                   # Modular WebSocket/BLE transports, One-Euro trackpad, & keyboard IME engine
└── server/                   # Legacy standalone Node.js server reference (optional)
```

---

## Troubleshooting

- **"Your connection is not private" in Android Chrome**: Install `mobkey-ca.crt` under **CA certificate** (not *VPN & app user certificate*), force-stop/reopen Chrome, and click **Refresh** in MobKey on PC if your Wi-Fi IP changed.
- **Phone cannot connect over Wi-Fi or Bluetooth PAN**: Check the **Firewall:** status inside MobKey on Windows and click **Allow (Admin)** to allow `MobKey.exe` on **Public** and **Private** networks.
- **Home Screen shortcut icon didn't appear via Chrome `Install app`**: On private local Wi-Fi IPs, choose **Chrome `⋮` → Add to home screen → Create shortcut**. On Xiaomi/Redmi/Oppo/Vivo phones, ensure **Home screen shortcuts** permission is enabled for Chrome in Android Settings.

---

## License

Released under the [MIT License](LICENSE).
