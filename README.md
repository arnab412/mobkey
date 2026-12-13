<div align="center">

<img src="docs/mobkey-hero.png" alt="MobKey — Wireless Mobile Touchpad & Keyboard for Windows" width="100%" />

<br/><br/>

[![Release](https://img.shields.io/github/v/release/arnab412/mobkey?style=for-the-badge&color=38bdf8&label=Download%20MobKey.exe)](https://github.com/arnab412/mobkey/releases/latest)
[![Official Website](https://img.shields.io/badge/Website-arnab412.github.io%2Fmobkey-2e7d5b?style=for-the-badge)](https://arnab412.github.io/mobkey/)
[![Platform](https://img.shields.io/badge/Host%20PC-Windows%2010%20%2F%2011-0284c7?style=for-the-badge&logo=windows)](https://github.com/arnab412/mobkey)
[![Mobile](https://img.shields.io/badge/Mobile%20Client-Android%20Chrome%20PWA-10b981?style=for-the-badge&logo=android)](https://github.com/arnab412/mobkey)
[![PRs Welcome](https://img.shields.io/badge/PRs-Welcome-8b5cf6?style=for-the-badge)](CONTRIBUTING.md)
[![Donate via UPI](https://img.shields.io/badge/Donate-UPI%20(GPay%20%7C%20PhonePe%20%7C%20Paytm)-10b981?style=for-the-badge)](https://arnab412.github.io/mobkey/donate.html)
[![Sponsor](https://img.shields.io/badge/Sponsor-MobKey-ec4899?style=for-the-badge&logo=githubsponsors)](#support--donate)
[![License: MIT](https://img.shields.io/badge/License-MIT-fbbf24?style=for-the-badge)](LICENSE)

*Turn your Android phone into an encrypted wireless touchpad, mouse, and multifunction PC keyboard for Windows — over Wi-Fi or Bluetooth — inside a single portable `MobKey.exe`.*

🌐 **[Visit Official MobKey Website & Setup Guide](https://arnab412.github.io/mobkey/)** · ⬇️ **[Download Latest Release](https://github.com/arnab412/mobkey/releases/latest)**

</div>

---

## Supported Platforms

| Role | Supported Platform | Requirements |
|---|---|---|
| **PC Host (Receiver)** | **Windows 10** & **Windows 11** (64-bit / x86) | Uses built-in **.NET Framework 4.x** — zero Node.js, Python, or external installer required |
| **Mobile Controller** | **Android Phones & Tablets** | **Google Chrome** (supports PWA Home Screen shortcut, TLS Root CA trust, Wake Lock, Wi-Fi `wss://`, Bluetooth PAN, & Web Bluetooth) |

> *Note: Currently built specifically for **Windows 10/11 PCs** controlled from **Android** mobile browsers.*

---

## Mobile Interface Preview

<div align="center">

<img src="docs/mobkey-ui-showcase.png" alt="MobKey Mobile UI Showcase — Nav, Multi & Side-by-Side 123 Numpad" width="100%" />

</div>

---

## Light 3-Minute Tutorial (How to Use MobKey)

<div align="center">

<img src="docs/mobkey-tutorial-flow.png" alt="MobKey 3-Minute Quick Tutorial" width="100%" />

</div>

### Step 1 — Run `MobKey.exe` on Your Windows PC
1. Download **`MobKey.exe`** from the [**Latest Release**](https://github.com/arnab412/mobkey/releases/latest) page and double-click it (portable — place it anywhere).
2. When Windows Firewall prompts, allow **`MobKey.exe`** on both **Private and Public** networks (or click **Allow (Admin)** inside MobKey Companion).
3. MobKey opens in the system tray showing your **6-digit Session PIN** and QR codes.

### Step 2 — One-Time Certificate Setup on Android
1. Connect your Windows PC and Android phone to the **same Wi-Fi** (or Android Mobile Hotspot).
2. In MobKey on Windows, select tab **`1. Install Cert (1st Time)`** and scan the QR code on Android Chrome (or open `http://<pc-ip>:8440/setup`).
3. Tap **`Download MobKey Root CA (/ca.crt)`**.
4. Open Android **Settings → Security & privacy → More security settings → Encryption & credentials → Install a certificate → CA certificate** *(Samsung: Other security settings → Install from device storage → CA certificate)*, tap **Install anyway**, and pick `mobkey-ca.crt`.
5. Force-close and reopen **Chrome** once so Android reloads the trusted certificate.

### Step 3 — Connect with Your 6-Digit PIN (Auto-Connects Next Time!)
1. Switch MobKey on Windows to tab **`2. Connect App (HTTPS)`** and scan the QR code (`https://<pc-ip>:8443/`).
2. Enter the **6-digit PIN** shown on your PC and leave **"Trust this device"** checked — future launches will reconnect automatically without re-typing a PIN.

### Step 4 — Pin to Your Android Home Screen
- Tap the **Install / Shortcut icon** in MobKey's top bar, or open Chrome **`⋮` → Add to home screen → Create shortcut**.
- Cached offline via `web/sw.js` so you can also launch MobKey cleanly over **Bluetooth** even when Wi-Fi is off!

---

## Why MobKey & Core Features

- **Single Portable Executable (`MobKey.exe`)**: Bundles the WinForms tray companion, QR generator, Root CA + dynamic SAN leaf certs, PIN & trusted-device security, sub-frame `SendInput` cursor pacer, embedded HTTPS/WSS + HTTP setup servers, optional BLE GATT server, and all `web/` assets.
- **Silk-Smooth Cursor & Scrolling**: Client coalesced touch sampling + adaptive One-Euro smoothing (`0%–100%`) + Windows `timeBeginPeriod(1)` dedicated pointer pacer thread + inertial 2-finger scrolling.
- **Sticky PC Modifiers (`Ctrl`, `Alt`, `Shift`, `Win`)**: Tap once to arm (blue LED) or double-tap/long-press to lock (green LED). Works seamlessly with virtual keys (`Esc`, `Tab`, `Del`, `F1–F12`, Arrows), Android soft-keyboard shortcuts (`Ctrl+C`, `Ctrl+V`, `Ctrl+A`), and touchpad/mouse clicks (`Ctrl+Click`, `Shift+Drag`, `Ctrl+Scroll` zoom).
- **Wi-Fi + Bluetooth Dual Transport**:
  - **Wi-Fi (`wss://`)**: Lowest latency over local Wi-Fi or mobile hotspot.
  - **Bluetooth PAN (`wss://`)**: Works on **all** Windows Bluetooth adapters via Android **Bluetooth tethering** + Windows **Join a Personal Area Network**.
  - **Direct Web Bluetooth (`BLE GATT`)**: Works directly offline on Windows adapters that support the **BLE Peripheral** role.

### Touchpad Gestures Reference
| Gesture / Control | Action |
|---|---|
| **1-Finger Drag** | Move cursor smoothly (adjustable sensitivity, acceleration, and smoothing) |
| **1-Finger Tap** | Left click (supports `Ctrl+Tap`, `Shift+Tap`, `Alt+Tap`) |
| **2-Finger Tap** | Right click |
| **Double-Tap, Hold & Drag** | Click-and-drag selection or window move |
| **2-Finger Drag** | Smooth vertical & horizontal scroll with inertia and Natural Scroll toggle |
| **2-Finger Pinch** | Zoom (`Ctrl + Mouse Wheel`) |
| **Left / Mid / Right Buttons** | Physical bottom click/hold buttons |

---

## Build From Source (Zero External Tools)

Compiles natively using Windows built-in `.NET Framework 4.x` (`csc.exe`):

```powershell
# Compile standalone MobKey.exe (embeds companion/*.cs, mobkey.ico, and web/ assets)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

# Run full offline diagnostics (crypto, certs, trust tokens, pointer pacer, key combos, HTTP/WSS)
.\MobKey.exe --self-test
```

Or double-click `Start-MobKey.bat` (`Start-MobKey.bat --rebuild` to force recompile).

---

## Project Architecture

```text
mobkey/
├── docs/                     # Showcase banners, UI previews & tutorial graphics
├── companion/                # Native Windows C# (.NET 4.8 WinForms + WinRT BLE) source
│   ├── Program.cs            # Entrypoint & --self-test verification suite
│   ├── LocalWebServer.cs     # Embedded HTTPS (:8443), RFC 6455 WSS, & HTTP CA setup (:8440)
│   ├── InputInjector.cs      # Sub-frame pointer pacer thread & Windows SendInput wrapper
│   ├── Security.cs           # 6-digit CSPRNG PIN, 5-attempt lockout, & SHA-256 trust tokens
│   ├── CertManager.cs        # Local Root CA, SAN leaf certs (%LocalAppData%\MobKey\certs), Firewall
│   ├── BleGattServer.cs      # Optional Windows WinRT BLE GATT Peripheral transport
│   ├── StatusForm.cs         # QR setup UI, live client monitor, & Trusted Device manager
│   ├── TrayAppContext.cs     # System tray menu & network IP monitor
│   └── QrCode.cs             # Self-contained QR matrix renderer
├── web/                      # Zero-dependency dark OLED mobile PWA (embedded inside MobKey.exe)
│   ├── index.html            # Ergonomic top-keyboard / bottom-touchpad UI
│   ├── setup.html            # Guided Android CA setup & shortcut instructions
│   ├── manifest.webmanifest  # Standalone PWA manifest & launcher icons
│   ├── sw.js                 # Offline-first Service Worker cache
│   ├── css/app.css           # Tactile 3D keycap styles & adaptive portrait/landscape layout
│   └── js/                   # Modular WebSocket/BLE transports, One-Euro trackpad, & keyboard IME engine
├── build.ps1                 # Single-EXE compiler script
└── Start-MobKey.bat          # Optional build-and-launch helper
```

---

## Troubleshooting

- **"Your connection is not private" in Android Chrome**: Install `mobkey-ca.crt` under **CA certificate** (not *VPN & app user certificate*), force-close/reopen Chrome, and click **Refresh** in MobKey on Windows if your IP changed.
- **Phone cannot reach PC over Wi-Fi or Bluetooth PAN**: Check **Firewall:** inside MobKey on Windows and click **Allow (Admin)** to allow `MobKey.exe` on **Public** and **Private** profiles.
- **Home Screen shortcut icon didn't appear via Chrome `Install app`**: On private local Wi-Fi IPs, choose **Chrome `⋮` → Add to home screen → Create shortcut**. On Xiaomi/Redmi/Oppo/Vivo phones, ensure **Home screen shortcuts** permission is enabled for Chrome in Android Settings.

---

## Collaborate & Contribute

MobKey is **100% open source** and contributions or long-term collaborations are welcome! Whether you build **Windows C# / `.NET` utilities**, **mobile web PWAs**, **Bluetooth networking**, or **UI/UX improvements**, you can help grow MobKey:

- **Cross-Platform Ports**: Linux (`uinput` / Wayland / X11) or macOS (`CGEvent`) host companions, and iOS Safari PWA refinements.
- **New Gestures & Shortcuts**: 3-finger window gestures, custom macro keys, or localization.
- **How to Start**:
  1. Read the [**Contributing & Build Guide**](CONTRIBUTING.md) (`build.ps1` + `--self-test`).
  2. Open a [**Collaboration / Feature Issue**](https://github.com/arnab412/mobkey/issues/new/choose) or submit a Pull Request!

---

## Support & Donate

If MobKey saves you from buying a separate wireless keyboard/mouse or makes controlling your PC from your couch or presentation desk effortless:

- **Give MobKey a GitHub Star ⭐** — it helps others discover this free open-source Windows touchpad & keyboard tool.
- **1-Click UPI Donation (India — GPay / PhonePe / Paytm / Jupiter / BHIM)**: [**Click here to Donate via UPI App or Scan QR**](https://arnab412.github.io/mobkey/donate.html) *(opens your installed UPI app directly on mobile or displays a live QR code on desktop)*.
- **GitHub Sponsors**: Use the **Sponsor** button at the top of the repository ([`.github/FUNDING.yml`](.github/FUNDING.yml)) or visit [**GitHub Sponsors (`@arnab412`)**](https://github.com/sponsors/arnab412).

---

## Keywords & Use Cases

> **Common Searches**: wireless touchpad for Windows 10/11 · use Android phone as PC mouse and keyboard · Wi-Fi remote trackpad · Bluetooth wireless mouse app without Play Store · portable single EXE Windows remote input · open-source Remote Mouse / Unified Remote alternative · low-latency sub-frame cursor smoothing · PWA wireless numpad and media controller for Windows.

---

## License

Released under the [MIT License](LICENSE). Please also follow our [Code of Conduct](CODE_OF_CONDUCT.md) when participating in issues and pull requests.
