# Hearing Aids — iPhone-to-PC USB Wireless Hub

Turn an **iPhone 13** plugged into a Windows 10/11 PC (without built-in Bluetooth) over Lightning USB into a low-latency wireless audio + microphone + Xbox controller hub for **AirPods Pro 2**, **Beats Studio 3** (including iOS **Audio Sharing**), and an **Xbox One S/X Wireless Controller (Model 1708)**.

## Key Features
- **Lightning USB (`usbmuxd`) transport:** Single multiplexed `TCP_NODELAY` binary stream (`127.0.0.1:27015` → iPhone `127.0.0.1:49420`), auto-reconnecting with zero manual `iproxy` commands.
- **PC-side Dual-Channel ChatMix:** Mixes **Game/Main** and optional **Discord/Chat** WASAPI loopback captures on Windows (48 kHz 16-bit stereo PCM, steady 5 ms clock, smooth algebraic soft limiter) with live synced sliders on both PC and iPhone.
- **Playback-first Audio Sharing & Selectable Mic Mode (Decision 1A):**
  - `Off` or **Mic Mute** ON → switches `AVAudioSession` cleanly to pure `.playback` for full **Audio Sharing** (AirPods Pro 2 + Beats Studio 3 together) and **Spatial Audio / Head Tracking**.
  - `iPhone Mic (Stereo Audio)` → `.playAndRecord` + `.allowBluetoothA2DP` (no HFP) + built-in iPhone mic so headphones stay stereo while talking on Discord.
  - `Headphone Mic (HFP)` → `.playAndRecord` + `.allowBluetooth` (with explicit mono quality warning).
- **Automatic Windows Speaker Switch & Crash-Safe Restore (Decision 2A):** Automatically switches Windows Default Playback to your Main/Game virtual endpoint on USB connect, saves your prior physical speaker ID to `%LocalAppData%\HearingAids\restore-state.json`, and restores it on disconnect, app exit, or post-crash startup.
- **Xbox Controller + Rumble Bridge:** Streams iOS `GCController` inputs to Windows via `ViGEmBus` virtual Xbox 360 controller, forwards XInput rumble back via `CoreHaptics` (`.leftHandle`/`.rightHandle`), and zeros all inputs after a `1.5 s` heartbeat timeout.
- **OLED-Black Gaming Mode:** Keeps the iPhone screen awake in foreground for `GCController` with a true-black ultra-dim mode.

---

## One-Time Windows Setup
1. **Apple USB Driver (`usbmuxd`):** Install **Apple Devices** (Microsoft Store) or **iTunes for Windows** (also installed automatically by AltStore/Sideloadly).
2. **ViGEmBus Driver:** Install the signed `ViGEmBus` driver (`ViGEmBus_1.22.0_x64_x86_arm64.exe`) for virtual Xbox 360 controller + rumble support.
3. **Virtual Audio Endpoints:**
   - *Single-Channel + Mic:* Install free **VB-Cable** + **VB Hi-Fi Cable** (2 virtual playback endpoints).
   - *Full Dual-Channel ChatMix + Mic:* Install **VoiceMeeter** or **VB-Cable + Hi-Fi Cable + VB-Cable A/B** (3 virtual endpoints: Game Default, Discord Output, and Virtual Mic).
   - In Discord: set **Output Device** to your Chat virtual cable (for ChatMix) and **Input Device** to the recording side of your Virtual Mic cable.
4. **Xbox One S/X Controller (Model 1708) Tip:** Connect your controller once via USB to Windows and update its firmware using the **Xbox Accessories** app to enable Bluetooth Low Energy (BLE) for smoother coexistence with AirPods Pro 2 and Beats Studio 3.

---

## Sideloading the iPhone App (No Mac Required)
1. Download `HearingAids-unsigned.ipa` from the latest green run in **GitHub Actions** (`Build & Test (Windows + iOS IPA)`).
2. Install onto your iPhone 13 using **AltStore**, **SideStore**, or **Sideloadly** with your free Apple ID (zero paid entitlements required).
3. Plug your iPhone 13 into your PC over Lightning USB, open **Hearing Aids** on both Windows and iPhone, and connect your headphones + Xbox controller to the iPhone.

---

## Local Development & Tests
- **Windows (.NET 8):**
  ```powershell
  dotnet build windows/HearingAids.sln -c Release
  dotnet test windows/HearingAids.sln -c Release
  ```
- **iOS Core (macOS / GitHub Actions `macos-15`):**
  ```bash
  cd ios/HearingAidsCore && swift test --verbose
  ```
- Both C# (`HearingAids.Core.Tests`) and Swift (`HearingAidsCoreTests`) validate bit-for-bit protocol parity against `shared/test-vectors/protocol-vectors.json`.
