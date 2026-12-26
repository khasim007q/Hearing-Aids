# Project Ledger — Hearing Aids (iPhone-to-PC USB Wireless Hub)

## 1. Project Snapshot
- **Workspace:** `C:\Users\HI\Downloads\Projects\Hearing Aids`
- **GitHub Remote:** `https://github.com/khasim007q/Hearing-Aids.git` (`main` branch, HEAD `5182301`)
- **CI / Artifacts:** Run `51999613691` — **PASS** (`HearingAids-Windows-x64` + `HearingAids-iOS-unsigned-ipa`)
- **Last Updated:** 2026-12-27
- **Spec & Plan:** `docs/superpowers/specs/2026-12-26-iphone-pc-bridge-design.md`, `docs/superpowers/plans/2026-12-27-iphone-pc-bridge.md`

## 2. Current State & Verified Capabilities
- **Windows Host (`windows/`):** `.NET 8` (`net8.0` Core + `net8.0-windows10.0.19041.0` WPF app, `TreatWarningsAsErrors=true`), Release build **0 warnings / 0 errors**, **42/42 xUnit tests passing** locally and on `windows-latest` CI.
  - Native `usbmuxd` TCP client (`127.0.0.1:27015` → iPhone `49420`, big-endian `htons` port, multi-device iteration, instant detach).
  - WASAPI loopback capture (Main/Game + optional Chat/Discord), `AudioFormatConverter` (Float32/PCM16/24/32, mono/stereo/quad/5.1/7.1, continuous cross-chunk resampling), steady 5 ms `ChatMixEngine` (algebraic soft-knee limiter above `0.75`, 8-frame underrun fade), `StreamingMicResampler` (zero-drop pull resampler to Virtual Mic `WasapiOut`).
  - `VigemGamepadHost` (`Nefarius.ViGEm.Client` virtual Xbox 360 + rumble) + `GamepadWatchdog` (`1.5 s` timeout neutralize).
  - `PolicyConfigSwitcher` (`IPolicyConfig`) + crash-safe `SpeakerRestoreStateMachine` (`%LocalAppData%\HearingAids\restore-state.json`) + tray + `SessionEnding`/`UnhandledException` hooks + Setup Diagnostics checklist.
- **iOS Client (`ios/`):** `HearingAidsCore` SwiftPM package + `HearingAidsApp` SwiftUI app (iOS 16+, XcodeGen `project.yml`, zero paid entitlements).
  - Verified on GitHub Actions `macos-15-intel` (`51999613691`): `swift test` PASS (cross-platform parity against `shared/test-vectors/protocol-vectors.json`), `xcodegen generate` + `xcodebuild CODE_SIGNING_ALLOWED=NO` PASS, `HearingAids-unsigned.ipa` artifact uploaded.
  - Zero-alloc `OSAllocatedUnfairLock` RT `PcmRingBuffer`, per-tap isolated `MicTapPipeline` (`AVAudioConverter` handles HFP 8/16 kHz & built-in 44.1/48 kHz), Decision 1A `.playback` vs `.playAndRecord` policy, serialized `GamepadService` (`GCController` + continuous looping `CHHapticEngine` rumble with `.default` fallback & `resetHandler`), `GamingModeView` (OLED black + Mic Mode dropdown + ChatMix + Master).

## 3. Active Invariants & Guardrails
- **Cross-Platform Protocol Parity:** Both C# (`ProtocolCodecTests`) and Swift (`ProtocolVectorTests`) validate bit-for-bit against `shared/test-vectors/protocol-vectors.json` (`HAID` v1, port `49420`, `ControlSync.TelemetryOnly` bit `0x04`).
- **Decision 1A & 2A:** Mic Off / Mic Muted → pure `.playback` (full Audio Sharing & Spatial Audio); Windows auto-switches default speakers on connect and restores on disconnect, app exit, or post-crash boot.
- **Zero Paid Entitlements:** `CODE_SIGNING_ALLOWED=NO` unsigned `.ipa` ready for AltStore / SideStore / Sideloadly.
- **CI-First Structured Testing Protocol (User Preference):** Offload heavy build/test/static-analysis runs to GitHub Actions (`.github/workflows/build.yml`) rather than burning local compute; fetch machine-readable structured results (`ci-report-windows` → `windows-summary.json` + `windows-tests.trx`, `ci-report-ios` → `ios-summary.json` + `ios-tests.xml`) via `gh run download <run-id> -n ci-report-windows -n ci-report-ios` instead of scraping verbose raw logs.
- **Local Toolchain:** `.NET 8.0.428` SDK installed user-locally at `%LocalAppData%\Microsoft\dotnet\dotnet.exe`.

## 4. Worktree & Branch Audit
- Branch: `main` synced with `origin/main` (`5182301`). Working tree clean after final ledger commit.

## 5. Next Session Queue (Prioritized Todo)
1. **Real Hardware Verification (User's PC + iPhone 13):** Install Windows prerequisites (Apple Devices/iTunes for `usbmuxd`, `ViGEmBus`, VB-Cable/Hi-Fi Cable or VoiceMeeter), update Xbox Model 1708 firmware once via Xbox Accessories app for BLE, sideload `HearingAids-unsigned.ipa` from GitHub Actions run `51999613691`, and test live audio + Audio Sharing (AirPods Pro 2 + Beats Studio 3) + Discord mic + Xbox rumble.
2. **Optional Hardware Tuning:** Verify `AudioSessionPolicy.classifyRoute` dual-output Audio Sharing detection (`a2dpCount + leCount >= 2`) on real W1 Beats Studio 3 + H2 AirPods Pro 2 hardware and fine-tune ring-buffer watermarks if BT jitter varies.

## 6. Recent Session Log
- **2026-12-27 (Full Build, Adversarial Audit & CI Verification):** Installed `.NET 8.0.428` SDK, authored plan, implemented full Windows `.NET 8` WPF + iOS SwiftUI + shared golden vectors + GitHub Actions CI. Dispatched fresh `pro` adversarial reviewer which surfaced 6 Critical, 13 Important, and 10 Minor findings. Fixed all 6 Critical, all 13 Important, and 9 Minor bugs/gaps with reproducing TDD tests (42/42 C# + Swift XCTests passing). Verified green Windows + macOS `.ipa` CI run `51999613691` (`5182301`).
