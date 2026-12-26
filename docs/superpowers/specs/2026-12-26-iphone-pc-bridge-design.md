# Hearing Aids — iPhone-to-PC USB Wireless Hub (Audio + Mic + Xbox Controller) Design Spec

**Date:** 2026-12-26
**Status:** Ready for User Approval
**Target Workspace:** `C:\Users\HI\Downloads\Projects\Hearing Aids`
**GitHub Repository:** `https://github.com/khasim007q/Hearing-Aids.git` (`main` branch)

---

## 1. Intent & Why

The user's Windows PC has no built-in Bluetooth hardware. They want to plug their **iPhone 13** into the PC over Lightning USB and turn it into a low-latency wireless hub so they can lean back, play story games with an **Xbox wireless controller**, listen through their **AirPods Pro 2** or **Beats Studio 3** (keeping Apple-native sound features unlocked), and talk on **Discord** simultaneously.

Why an iPhone 13 bridge instead of a basic USB Bluetooth dongle or an older Android phone:
- **Apple headphone features stay unlocked:** AirPods Pro 2 and Beats Studio 3 are Apple-chip AAC devices. Keeping them paired to the iPhone 13 preserves ANC, Transparency, Adaptive Audio, Spatial Audio, and native iOS **Audio Sharing** (listening on both pairs at once).
- **Stronger Bluetooth 5.0 & controller rumble:** Unlike an older Bluetooth 4.2 Android phone, the iPhone 13 handles simultaneous Xbox controller + Bluetooth headphones reliably and supports forwarding Xbox controller rumble/haptics via `CoreHaptics`.
- **No mono audio downgrade on Discord:** The app lets the user route Discord's microphone through the iPhone 13's built-in mic while keeping Bluetooth headphones locked in crisp stereo A2DP—with an on-screen dropdown to switch to the headphone mic (HFP) or turn mic off whenever desired.

---

## 2. Goals, Non-Goals, and Anti-Goals

### Goals
1. **Low-latency Lightning USB transport:** Connect Windows directly to the iPhone over Apple's local USB tunnel (`usbmuxd`), targeting `< 5 ms` transport latency for controller inputs and `~20–35 ms` PC-to-iPhone audio pipeline overhead (prior to Bluetooth AAC codec delay).
2. **Full Xbox controller bridge with rumble:** Capture all standard Xbox Wireless Controller inputs on iOS (`GCController`) and expose them to Windows games as a native virtual Xbox 360 controller (`ViGEmBus`), forwarding XInput vibration/rumble back to the controller via `CHHapticEngine`.
3. **Multi-stream PC audio + ChatMix:**
   - Mix multiple PC audio sources (Game, Discord, YouTube/Spotify) seamlessly into the headphones.
   - Support **Dual-Channel ChatMix** (independent **Game/Main** and **Discord/Chat** capture inputs on Windows, mixed on the PC with live synced Game vs. Chat balance sliders on both the iPhone and PC apps).
   - Gracefully operate in **Single-Channel mode** if the user only configures one Windows capture source.
4. **Apple headphone feature & Audio Sharing compatibility:** Output standard stereo 48 kHz audio through iOS `AVAudioEngine` so ANC, Transparency, Adaptive Audio, Spatial Audio, and iOS Control Center **Audio Sharing** (AirPods Pro 2 + Beats Studio 3 simultaneously) work natively.
5. **Selectable Mic Mode dropdown + Playback-First Audio Sharing policy (synced on iPhone & PC):**
   - **iPhone Mic (Stereo Audio)** *(default when unmuted)*: Uses `.playAndRecord` with `.allowBluetoothA2DP` (omitting `.allowBluetooth` HFP) + `setPreferredInput(.builtInMic)` to capture voice from the iPhone 13's built-in mic and feed Discord's virtual Windows mic while locking headphones to stereo A2DP. Clearly notes in UI that simultaneous iOS Audio Sharing may require switching Mic to `Off` or tapping **Mic Mute**.
   - **Headphone Mic (HFP)**: Uses `.playAndRecord` with `.allowBluetooth` so AirPods/Beats mic can be used when farther from the phone (UI explicitly warns that Bluetooth switches playback to mono call quality).
   - **Off (Use PC Mic)** *(or whenever **Mic Mute** is toggled on)*: Tears down mic input capture and switches `AVAudioSession` cleanly to pure `.playback`, guaranteeing full **Audio Sharing** and **Spatial Audio / Head Tracking** compatibility with zero `.playAndRecord` contention.
6. **Automatic Windows speaker switching & crash-safe restore:**
   - On USB connect, automatically switches Windows' Default Playback device to the configured Main/Game virtual audio endpoint so room speakers go silent immediately.
   - Persists the user's prior physical speaker device ID to disk before switching so that disconnecting the iPhone, closing the app, or recovering after an unexpected crash automatically restores the user's normal PC speakers.
   - Includes a setting toggle to disable automatic default-device switching for users who prefer VoiceMeeter/manual routing.
7. **Lean-back OLED Gaming Mode on iPhone:** Keeps the iOS screen awake (required by iOS for foreground `GCController` input) with a dim OLED-black mode displaying minimal status, live audio route/profile, ChatMix slider, Mic Mode dropdown, and Mic Mute toggle.
8. **Free 7-day sideloadable build pipeline:** Automated GitHub Actions macOS build (`khasim007q/Hearing-Aids`, `main` branch) producing an unsigned `.ipa` compatible with free Apple ID sideloading tools (AltStore, SideStore, Sideloadly) — no local Mac required.

### Non-Goals (v1)
- **Wi-Fi / wireless phone-to-PC transport:** USB-only in v1 (transport layer stays cleanly abstracted so UDP/Wi-Fi can be added in v2).
- **Emulating a raw USB Bluetooth HCI radio:** Impossible on stock iOS and would strip Apple headphone features.
- **Android / Huawei Nova 3e support:** Out of scope after user selected iPhone 13.
- **macOS or Linux PC host support:** Windows 10/11 only.
- **Custom unsigned Windows kernel drivers:** Relies exclusively on established signed drivers (`ViGEmBus`, `Apple Mobile Device Support`, and standard virtual audio cables).

### Anti-Goals (Failure Conditions)
- **Audio drift, crackles, or dropouts** over multi-hour sessions (must actively manage ring-buffer watermarks / clock drift between Windows audio clock and iOS CoreAudio clock).
- **Silent downgrade to HFP mono** when "iPhone Mic (Stereo Audio)" is active (must enforce `.allowBluetoothA2DP` without `.allowBluetooth`, explicitly select `.builtInMic`, listen to `AVAudioSession.routeChangeNotification`, and surface the real active route/profile in UI).
- **Leaving the user's PC muted after unplugging or crashing:** Must persist prior default speaker ID to disk before switching and restore on disconnect, app exit, or next startup recovery.
- **Stuck controller buttons on disconnect:** If USB drops or heartbeat times out (`1.5 s`), Windows must immediately zero all virtual Xbox controller inputs and stop rumble.
- **Manual CLI ritual before every gaming session:** The Windows app must auto-detect the plugged-in iPhone via `usbmuxd`, auto-reconnect when the iOS app opens, persist selected audio devices, and display a clear setup checklist for required Windows drivers.

---

## 3. Constraints

### iPhone 13 / iOS Constraints
- **Foreground controller requirement:** iOS only delivers `GCController` events while the app is in the foreground. The app must set `UIApplication.shared.isIdleTimerDisabled = true` while connected and offer a dim OLED-black Gaming Mode.
- **7-day free Apple ID sideloading:** Must use **zero paid-only Apple entitlements** (no MFi External Accessory, no Push Notifications, no Network Extensions). Only standard APIs (`Network.framework` listening on `127.0.0.1`, `AVFoundation`, `GameController`, `CoreHaptics`) are permitted.
- **No local Mac:** The user is on Windows, so compilation of the iOS `.ipa` runs on GitHub Actions (`macos-15`) in `khasim007q/Hearing-Aids` using `XcodeGen` (`project.yml`) and `xcodebuild` with `CODE_SIGNING_ALLOWED=NO`, packaging an unsigned `.ipa` ready for AltStore/SideStore/Sideloadly.
- **Bluetooth Classic & Audio Sharing iOS rules:**
  - iOS cannot run A2DP stereo playback and Bluetooth HFP microphone input simultaneously on the same headset.
  - Native iOS Audio Sharing (AirPods Pro 2 + Beats Studio 3 simultaneously) and system Spatial Audio are built around `.playback`; transitioning cleanly to `.playback` when Mic Mode is `Off` or **Mic Mute** is enabled avoids `.playAndRecord` conflicts.

### Windows 10/11 Constraints
- **USB tunnel dependency:** Requires **Apple Mobile Device Support** (`usbmuxd` listening on `127.0.0.1:27015`), which is already installed by iTunes, Apple Devices, or AltStore.
- **Virtual gamepad dependency:** Requires **ViGEmBus** (signed open-source virtual Xbox 360 controller driver).
- **Virtual audio routing dependency:** To keep PC physical speakers quiet while capturing Game + Discord independently AND exposing the iPhone mic to Discord, Windows needs virtual audio endpoints:
  - **Single-Channel + Mic minimum:** 2 virtual audio endpoints (e.g., free **VB-Cable** for the Discord virtual mic + free **VB Hi-Fi Cable** or **VoiceMeeter** for PC playback capture).
  - **Full ChatMix + Mic:** 3 virtual audio endpoints (**Game/Main playback**, **Chat/Discord playback**, and **Virtual Mic** — achievable for \$0 using **VoiceMeeter** or **VB-Cable + Hi-Fi Cable + an unused silent output**, or **VB-Cable A+B**).
  - The Windows app stays vendor-agnostic: it enumerates all Windows WASAPI playback endpoints for **Main/Game Capture**, optional **Chat/Discord Capture**, and **Virtual Mic Output** (where the app writes incoming iPhone mic audio into the cable's playback side so Discord reads its recording side).
- **Default device switching:** Uses the Windows `IPolicyConfig` COM interface (`SetDefaultEndpoint`) for Windows 10/11 default playback switching, backed by a persisted restore file (`%LocalAppData%\HearingAids\restore-state.json`) so prior speakers are restored reliably even after an unclean shutdown.

---

## 4. Approaches Considered & Selected

| Approach | Summary | Trade-offs | Decision |
|---|---|---|---|
| **1. USB Hub — Single Mixed Stream** | Lightning USB via `usbmuxd`, 1 mixed PC audio stream, ViGEmBus controller + rumble, Mic Mode dropdown | Lowest latency, simplest Windows audio setup, no separate Game/Discord balance | **Base architecture selected** |
| **2. USB Hub + Dual-Channel ChatMix** | Same `usbmuxd` USB hub, plus 2 PC capture endpoints (Game + Chat) with live synced balance sliders | Adds Game vs. Discord ChatMix control while leaned back; requires configuring an extra virtual audio device on Windows | **Merged into selected design** (gracefully supports both 1-channel and 2-channel ChatMix) |
| **3. Local 5 GHz Wi-Fi (UDP)** | Same apps/drivers over home Wi-Fi instead of Lightning cable | Lets phone sit on couch away from PC, but adds Wi-Fi jitter/dropouts and battery drain | **Deferred to v2** (keep transport abstracted) |

**Selected approach:** **Approach 1 + ChatMix (Approach 2)** — Lightning USB (`usbmuxd`) hub with full multi-stream support (all PC apps mixed, optional dual-channel Game/Discord ChatMix mixed on PC before transmission, native iOS Audio Sharing to Beats Studio 3 + AirPods Pro 2, Xbox controller + rumble, Playback-first Mic Mode/Mute lifecycle, and automatic Windows speaker switching/restoration).

---

## 5. Technical Decisions

### Decisions Made by the User
- **Target phone:** iPhone 13 via 7-day free sideloading renewal.
- **Target headphones:** AirPods Pro 2 and Beats Studio 3 (including simultaneous listening via iOS Audio Sharing).
- **Controller:** **Xbox One S/X Wireless Controller (Model 1708, Bluetooth)** paired to the iPhone 13 (standard XInput buttons/sticks/triggers + 2 grip rumble motors via `CHHapticEngine` `.leftHandle`/`.rightHandle`; no Series Share button mapping required). *Setup tip:* include a note in the Windows setup checklist recommending updating Model 1708 firmware once via the Windows Xbox Accessories app to enable Bluetooth Low Energy (BLE) for smoother coexistence with AirPods Pro 2 / Beats Studio 3.
- **Transport:** Lightning USB for lowest latency (v1).
- **Voice input:** Selectable Mic Mode dropdown (`iPhone Mic (Stereo Audio)`, `Headphone Mic (HFP)`, `Off`).
- **Multi-stream audio:** Support multiple PC apps at once, iOS Audio Sharing across both headphones, and separate Game vs. Discord ChatMix volume control.
- **iOS Audio Sharing vs. Mic policy (Decision 1A):** Explicit Mic Mode + Playback-first when muted/off — switching Mic Mode to `Off` or enabling **Mic Mute** cleanly switches `AVAudioSession` to `.playback` (guaranteeing full Audio Sharing & Spatial Audio); unmuted `iPhone Mic` runs `.playAndRecord` + `.allowBluetoothA2DP` + `.builtInMic` and surfaces a clear UI hint if Audio Sharing is desired.
- **Windows speaker lifecycle (Decision 2A):** Automatically switch Windows Default Playback to the configured Main/Game virtual audio endpoint when the iPhone connects, and automatically restore the user's prior physical speakers on disconnect, exit, or crash recovery (with an optional toggle to disable auto-switching).
- **GitHub repository:** `https://github.com/khasim007q/Hearing-Aids.git` (`main` branch) for source hosting and GitHub Actions macOS `.ipa` builds.

### Architecture Calls Made by the Designer *(for user check during approval)*
1. **PC-side ChatMix mixing (our call):** Capture Game/Main and Chat/Discord on Windows, apply the live Game/Chat/Master gain curves on the PC, and transmit **one** mixed 48 kHz 16-bit stereo PCM stream over USB. *Reason:* Guarantees zero clock drift between Game and Chat, halves USB audio bandwidth (~1.5 Mbps), keeps the iOS audio engine minimal, and still responds instantaneously (`< 5 ms`) to ChatMix slider drags from either the iPhone or PC UI.
2. **Device-based ChatMix capture on Windows (our call):** Capture two selectable Windows WASAPI loopback devices (e.g., Game default output + Discord's configured output device) rather than Windows Process Loopback PID tracking. *Reason:* Works across all Windows 10/11 versions, survives Discord restarts/updates without losing hooks, works with any voice app (Discord, browser, Xbox Game Bar), and naturally keeps room speakers silent when routed to virtual cables.
3. **Windows tech stack (our call):** **C# (.NET 8, WPF)** with `NAudio` (event-driven WASAPI capture/render), `Nefarius.ViGEm.Client` (official ViGEmBus wrapper), `IPolicyConfig` COM interop for automatic default-device switching, and a built-in lightweight `usbmuxd` TCP client (`127.0.0.1:27015`). *Reason:* First-class ViGEmBus & WASAPI support, single self-contained `.exe`, no Python runtime or bundled `iproxy` executables needed.
4. **iOS tech stack & build pipeline (our call):** Native **Swift / SwiftUI** (iOS 16+ deployment target), `Network.framework` (`NWListener` on `127.0.0.1`), `AVAudioEngine` + `AVAudioSession`, `GameController` + `CoreHaptics`, defined with **XcodeGen** (`project.yml`) and built via **GitHub Actions** (`macos-15`) into an unsigned `.ipa` artifact. *Reason:* Zero Mac required locally, reproducible builds, zero paid entitlements.
5. **Single multiplexed USB TCP stream with `TCP_NODELAY` (our call):** One framed binary TCP connection over `usbmuxd` carrying small 5 ms audio packets (~960 bytes stereo PCM), 20-byte gamepad packets, 8-byte rumble packets, heartbeats, and synced control/telemetry messages. *Reason:* At USB 2.0 speeds (480 Mbps), 960-byte frames transmit in `< 0.05 ms`, eliminating head-of-line delay while avoiding multi-socket reconnect races.

---

## 6. Component Overview

```
┌─────────────────────────────────────────┐          Lightning USB          ┌──────────────────────────────────────────┐
│            Windows PC (.NET 8)          │         (usbmuxd TCP)           │          iPhone 13 (Swift/SwiftUI)       │
│                                         │                                 │                                          │
│  [Auto Default-Device Switcher]         │                                 │  NWListener (127.0.0.1:PORT)             │
│   (IPolicyConfig + crash-safe restore)  │                                 │                                          │
│                                         │                                 │                                          │
│  [WASAPI Loopback: Main/Game] ──┐       │                                 │                                          │
│                                 ├─►Mix──┼──► AUDIO_DOWN (48kHz stereo) ──►┼──► RingBuffer ─► AVAudioEngine ──► BT5.0 │
│  [WASAPI Loopback: Chat]      ──┘  ▲    │                                 │                      (AirPods Pro 2 /    │
│                                    │    │                                 │                       Beats Studio 3 /   │
│  [WASAPI Render: Virtual Mic] ◄────┼────┼◄── AUDIO_UP (48kHz mono) ───────┼◄── AVAudioEngine Tap (when unmuted)      │
│    (feeds Discord Input)           │    │                                 │     [.playback when Off or Mic Muted]    │
│                                    │    │                                 │                                          │
│  [ViGEmBus Virtual Xbox 360]  ◄────┼────┼◄── GAMEPAD_STATE ───────────────┼◄── GCController (Xbox Wireless)          │
│       └── XInput Rumble ───────────┼────┼──► RUMBLE_STATE ───────────────►┼──► CHHapticEngine (Controller Haptics)   │
│                                    │    │                                 │                                          │
│  [WPF UI + Tray + Setup Check] ◄───┴────┼◄─► CONTROL_SYNC / HEARTBEAT ───►┼◄─► SwiftUI + OLED Gaming Mode            │
└─────────────────────────────────────────┘                                 └──────────────────────────────────────────┘
```

### Core Message Types
- `HELLO`: Protocol version, audio format negotiation (48 kHz, 16-bit LE), initial state sync.
- `HEARTBEAT`: Sent every 500 ms; 1.5 s timeout triggers clean disconnect, virtual Xbox controller neutral reset, and automatic Windows speaker restore.
- `AUDIO_DOWN`: 48 kHz stereo 16-bit PCM, 5 ms frames (240 samples/ch = 960 bytes), monotonic sequence counter.
- `AUDIO_UP`: 48 kHz mono 16-bit PCM, 10 ms frames (480 samples = 960 bytes), transmitted only when Mic Mode ≠ `Off` and `micMuted == false`.
- `GAMEPAD_STATE`: Buttons bitmask (`uint16`), left/right triggers (`uint8`), left/right stick X/Y (`int16`); sent immediately on button/axis delta + 60 Hz keepalive while active.
- `RUMBLE_STATE`: Left (low-freq) motor `uint8`, right (high-freq) motor `uint8`.
- `CONTROL_SYNC`: Mic Mode (`iphone_mic` | `headphone_hfp` | `off`), Game gain (`0..100`), Chat gain (`0..100`), Master volume (`0..100`), Mic mute (`bool`), iOS active audio session category (`.playback` | `.playAndRecord`), iOS active route name & Bluetooth profile telemetry (`A2DP` / `HFP` / `Audio Sharing` / `Speaker`), connected controller name.

### Audio Stability & Route Protection Requirements
- **Clock drift compensation:** Both the iOS playback ring buffer and Windows virtual-mic playback ring buffer must track fill level against a target latency window (e.g., 15–25 ms nominal) and gently drop or repeat a single PCM sample frame (or apply tiny fractional resampling) if drift exceeds bounds, preventing audible pops or gradual latency creep.
- **Silent loopback handling:** WASAPI loopback stops delivering packets when an endpoint is completely silent. The Windows mixer must run on a steady 5 ms clock (mixing latest available samples from Main and Chat, filling zeros on silence) so the iPhone stream stays smoothly clocked without buffer starvation on scene transitions.
- **iOS `AVAudioSession` & `AVAudioEngine` transition safety:** Switching between `.playback` (Mic `Off` or **Mic Mute** ON) and `.playAndRecord` (`iPhone Mic` or `Headphone Mic` unmuted) must serialize stop → reconfigure category/preferred input → rebuild/restart `AVAudioEngine` safely on a dedicated audio-control queue (never deadlocking the real-time audio render callback), and broadcast updated route/category state over `CONTROL_SYNC`.
- **iOS route-change enforcement:** On `AVAudioSession.routeChangeNotification` (e.g., opening AirPods case, switching to Beats Studio 3, or enabling Audio Sharing), re-apply `.builtInMic` only when actively in unmuted `iPhone Mic` mode, and always push updated route/profile telemetry to both UIs.

---

## 7. What's Left to the Builder

- Exact binary packet framing (header bytes, endianness, magic/length framing) and shared protocol test vectors.
- Specific ring-buffer capacities, drift watermark thresholds, and soft-clipping/limiter curve in the PC ChatMix mixer.
- Exact WPF and SwiftUI visual layouts, icons, and OLED-black dim threshold/wake gesture.
- XcodeGen `project.yml` layout, bundle ID configuration, and GitHub Actions workflow details.
- Unit tests (protocol codec, ChatMix gain/clipping math, ring-buffer drift handling, gamepad deadzone/mapping, crash-safe speaker restore state machine) and manual hardware verification checklist.
