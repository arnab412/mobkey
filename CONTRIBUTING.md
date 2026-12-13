# Contributing & Collaborating on MobKey

Thank you for your interest in contributing to **MobKey** — the open-source, zero-dependency wireless touchpad and keyboard controller for **Windows 10/11** and **Android**.

Whether you want to fix a bug, refine mobile ergonomics, build a companion port for macOS/Linux, or translate the setup guide, collaborations are warmly welcome!

---

## High-Impact Areas for Collaboration

- **Cross-Platform Companion Hosts**: Porting the lightweight Windows C# companion (`LocalWebServer`, PIN/trust security, and native input injection) to **Linux** (`uinput` / `xdotool` / Wayland) or **macOS** (`CGEvent`).
- **iOS / Safari Support**: Improving iOS Home Screen PWA ergonomics and fallback WebSocket/HTTP onboarding.
- **Touchpad & Pointer Physics**: New multi-finger gestures (3-finger desktop swipe, app switcher), precision scroll tuning, or gaming mouse toggle.
- **Keyboard Layouts & Macros**: Custom programmable macro keys, per-app shortcut profiles, or regional keyboard layouts.
- **Accessibility & Localization**: Screen reader labels and localized UI translations.

---

## Development & Verification Setup

1. **Fork & Clone** the repository:
   ```powershell
   git clone https://github.com/arnab412/mobkey.git
   cd mobkey
   ```
2. **Edit Source**:
   - Windows Companion (C# / .NET Framework 4.8 WinForms + WinRT BLE): `companion/*.cs`
   - Mobile PWA UI (Zero-dependency HTML/CSS/ES Modules): `web/`
   - Whenever changing `web/` files, bump `CACHE_NAME` in `web/sw.js` so installed PWAs pick up updates.
3. **Verify Before Opening a PR**:
   ```powershell
   # Verify JavaScript syntax
   node --check web/sw.js
   Get-ChildItem web/js/*.js | ForEach-Object { node --check $_.FullName }

   # Build standalone MobKey.exe (uses built-in Windows Framework64 csc.exe)
   powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

   # Run offline self-test suite (crypto, certs, pointer pacer, key combos, HTTP/WSS)
   .\MobKey.exe --self-test
   ```
4. **Open a Pull Request**:
   - Keep changes focused, preserve zero external runtime dependencies, and avoid adding compiled binaries (`.exe`) or test certificates (`certs/`, `*.pfx`, `*.crt`) to commits.
   - Use our Pull Request template and reference the related Issue.

---

## Community Support & Ideas
- Report bugs or propose features via [**GitHub Issues**](https://github.com/arnab412/mobkey/issues).
- Interested in co-maintaining or building a major feature? Open a **Collaboration Proposal** issue to discuss architecture first!
