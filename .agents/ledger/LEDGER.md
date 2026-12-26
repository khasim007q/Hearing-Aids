# Project Ledger — Hearing Aids (iPhone-to-PC USB Wireless Hub)

## 1. Project Snapshot
- **Workspace:** `C:\Users\HI\Downloads\Projects\Hearing Aids`
- **GitHub Remote:** `https://github.com/khasim007q/Hearing-Aids.git` (`main` branch; user connected GitHub account via plugin; push via `git remote add origin https://github.com/khasim007q/Hearing-Aids.git && git branch -M main && git push -u origin main` once ready)
- **Git / Worktree:** Not initialized yet (greenfield — awaiting user approval of finalized design spec)
- **Last Updated:** 2026-12-26
- **Origin Conversation:** [Android Phone As Bluetooth Dongle](conversation://b0d02035-57aa-4c2f-840a-b5681e315e54)

## 2. Current State & Verified Capabilities
- **Stage:** `brainstorming` — full design specification updated with builder-check answers and ready for user approval at `docs/superpowers/specs/2026-12-26-iphone-pc-bridge-design.md`.
- **Builder Check:** Completed and both open decisions resolved by user (`1A`, `2A`, GitHub repo confirmed).
- **Code / Build:** No product code scaffolded yet (gated on user approval of the written design doc per `brainstorming` skill).

## 3. Active Invariants & Guardrails
- **Target Hardware:** Windows 10/11 PC (no Bluetooth) + **iPhone 13** (7-day free Apple ID sideloading via AltStore/SideStore/Sideloadly) + **AirPods Pro 2** + **Beats Studio 3** + **Xbox One S/X Controller (Model 1708, Bluetooth)** *(recommend updating controller firmware once via Windows Xbox Accessories app to enable BLE for better BT coexistence & lower latency)*.
- **Transport (v1):** Lightning USB via Apple `usbmuxd` (`127.0.0.1:27015` → iOS `NWListener` on `127.0.0.1`), single multiplexed `TCP_NODELAY` stream.
- **Audio & Mic Policy (Decision 1A):**
  - Multi-stream PC audio + **Dual-Channel ChatMix** (Game vs. Discord balance sliders synced across PC & iOS, mixed on PC before sending 48 kHz 16-bit stereo PCM).
  - **Mic Mode = `Off` OR `Mic Mute` ON** → switches `AVAudioSession` cleanly to pure `.playback` (guaranteeing full iOS **Audio Sharing** to Beats Studio 3 + AirPods Pro 2 and **Spatial Audio / Head Tracking**).
  - **Mic Mode = `iPhone Mic` (unmuted)** → `.playAndRecord` + `.allowBluetoothA2DP` (no `.allowBluetooth`) + `setPreferredInput(.builtInMic)` for stereo A2DP + iPhone mic.
  - **Mic Mode = `Headphone Mic (HFP)` (unmuted)** → `.playAndRecord` + `.allowBluetooth` (mono HFP warning in UI).
- **Windows Speaker Restore (Decision 2A):** Automatically switch Windows Default Playback (`IPolicyConfig`) to the configured Main/Game virtual audio endpoint on USB connect, persist prior physical speaker ID to `%LocalAppData%\HearingAids\restore-state.json`, and restore automatically on disconnect, app exit, or crash recovery (with toggle to disable for VoiceMeeter).
- **Controller:** iOS `GCController` → Windows `ViGEmBus` virtual Xbox 360 controller + bidirectional rumble via `CHHapticEngine`; zero all inputs on `1.5 s` heartbeat timeout; dim OLED-black screen-awake Gaming Mode.
- **Zero Paid Apple Entitlements & No Local Mac:** iOS `.ipa` built via GitHub Actions (`macos-15` + XcodeGen + `CODE_SIGNING_ALLOWED=NO`) in `khasim007q/Hearing-Aids`.
- **Windows Stack (designer call):** C# (.NET 8, WPF, `NAudio`, `Nefarius.ViGEm.Client`, `IPolicyConfig`, native `usbmuxd` TCP client).

## 4. Worktree & Branch Audit
- None yet (`git init` + push to `khasim007q/Hearing-Aids` pending design approval and planning).

## 5. Next Session Queue (Prioritized Todo)
1. **Get User Approval of Design Spec:** User reviews `docs/superpowers/specs/2026-12-26-iphone-pc-bridge-design.md` and the 5 designer calls.
2. **Invoke `writing-plans`:** Create detailed step-by-step implementation plan (Windows `.NET 8` WPF app, SwiftUI iOS app + XcodeGen, shared binary protocol + tests, GitHub Actions `.ipa` workflow).
3. **Initialize Repo & Build (`Hearing Aids`):** `git init`, add `origin https://github.com/khasim007q/Hearing-Aids.git`, build & verify Windows app + unit tests locally, push to `main` and verify GitHub Actions macOS `.ipa` artifact build.

## 6. Recent Session Log
- **2026-12-26 (Spec Finalized):** Completed builder review; user chose **1A** (Playback-first `.playback` when Mic Off/Muted for full Audio Sharing & Spatial Audio), **2A** (auto-switch Windows default speakers on connect with crash-safe restore), and provided GitHub repo `https://github.com/khasim007q/Hearing-Aids.git`. Updated design spec & ledger; awaiting final user approval of design doc before invoking `writing-plans`.
