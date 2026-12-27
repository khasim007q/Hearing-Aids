# Project Ledger — Hearing Aids (iPhone-to-PC USB Wireless Hub)

## 1. Project Snapshot
- **Workspace:** `C:\Users\HI\Downloads\Projects\Hearing Aids`
- **GitHub Remote:** `https://github.com/khasim007q/Hearing-Aids.git` (`main` branch, CI HEAD `ec1dc19`)
- **Latest Verified CI Run:** Run `52054155220` — **100% PASS** (`ci-report-windows`, `ci-report-ios`, `HearingAids-Windows-x64`, `HearingAids-iOS-unsigned-ipa`)
- **Last Updated:** 2026-12-27
- **Spec & Plan:** `docs/superpowers/specs/2026-12-26-iphone-pc-bridge-design.md`, `docs/superpowers/plans/2026-12-27-iphone-pc-bridge.md`

## 2. Current State & Verified Capabilities
- **Windows Host (`windows/`):** `.NET 8` Core + WPF app + `HearingAids.E2EHarness` (`TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`), Release build **0 warnings / 0 errors**, **42/42 C# xUnit tests PASS**.
- **iOS Client (`ios/`):** `HearingAidsCore` SwiftPM library + `HearingAidsCoreCLI` harness + `HearingAidsApp` SwiftUI app (iOS 16+, XcodeGen `project.yml`, zero paid entitlements). **13/13 Swift XCTests PASS**, unsigned `.ipa` (`198,449 bytes`, 0 entitlements files).
- **Pytest End-to-End, Eval & Benchmark Suite (`tests/e2e/`):**
  - **Windows CI (`11/11 PASS`):** Mock Apple `usbmuxd` multi-device USB discovery (`htons(49420)=3265`, skips Wi-Fi & non-listening iPad), full `HAID` session, heartbeat timeout gamepad neutralization + speaker restore, cross-process `SIGKILL` crash recovery, corrupted 1-byte fragmented TCP stream resync, audio SNR (`90.85 dB` @ 48/96k, `62.39 dB` @ 44.1→48k), ChatMix isolation (`118.7 / 145.0 dB`) + soft limiter, 48→44.1k mic resampler (`0.0018%` drift), ring buffer drift+stall recovery (`20.0 ms`, 0 underruns), C# DSP/codec benchmarks (`chatmix_5ms_frame` p99 `4.7 µs`, `live_tcp_loopback_rtt` p95 `0.112 ms`).
  - **macOS CI (`3/3 PASS`):** Python ↔ Swift `HearingAidsCoreCLI` golden vector & corruption resync interop, Decision 1A policy eval, Swift zero-alloc CoreAudio RT `PcmRingBuffer` benchmark (`512f` p99 `6.43 µs`, `411k ops/s`).

## 3. Active Invariants & Guardrails
- **Cross-Platform Protocol Parity:** C# (`ProtocolCodecTests`), Swift (`ProtocolVectorTests` + `HearingAidsCoreCLI`), and Python (`haid_protocol.py`) all match `shared/test-vectors/protocol-vectors.json` bit-for-bit (`HAID` v1, port `49420`, `TelemetryOnly` bit `0x04`).
- **Decision 1A & 2A:** Mic Off / Mic Muted → pure `.playback` (full Audio Sharing & Spatial Audio); Windows auto-switches default speakers on connect and restores on disconnect, app exit, or post-crash boot.
- **Zero Paid Entitlements:** `CODE_SIGNING_ALLOWED=NO` unsigned `.ipa` verified with 0 `.entitlements` files.
- **CI-First Structured Testing Protocol (User Preference):** Run tests, evals, benchmarks, and static analysis on GitHub Actions (`.github/workflows/build.yml`) and fetch structured JSON/TRX/JUnit artifacts (`gh run download <id> -n ci-report-windows -n ci-report-ios`) to save local compute and avoid raw log scraping.

## 4. Worktree & Branch Audit
- Branch: `main` synced with `origin/main`. Working tree clean (`ci-reports/` gitignored).

## 5. Next Session Queue (Prioritized Todo)
1. **Real Hardware Verification (User's PC + iPhone 13):** Download `HearingAids-Windows-x64` & `HearingAids-iOS-unsigned-ipa` from Run `52054155220`, install Windows drivers (Apple Devices/iTunes `usbmuxd`, `ViGEmBus`, VB-Cable/VoiceMeeter), update Xbox Model 1708 BLE firmware, sideload `.ipa`, and verify live AirPods Pro 2 + Beats Studio 3 Audio Sharing + Discord mic + Xbox rumble.
2. **Hardware Telemetry Tuning:** Confirm `AudioSessionPolicy.classifyRoute` dual-output Audio Sharing badge on real W1 Beats Studio 3 + H2 AirPods Pro 2 firmware and tune ring-buffer watermarks if needed.

## 6. Recent Session Log
- **2026-12-27 (Pytest E2E, Evals & Benchmarks + CI Verification):** Built `HearingAids.E2EHarness` (.NET 8) and `HearingAidsCoreCLI` (SwiftPM) plus full `tests/e2e/` pytest suite (mock Apple `usbmuxd`, TCP fuzz/timeout/crash recovery, DFT SNR/isolation/drift evals, C#/Swift/TCP latency benchmarks). Fixed macOS `swift test --parallel --xunit-output` reporting gap. Verified 100% green GitHub Actions Run `52054155220` (`ec1dc19`) and downloaded structured JSON reports for both platforms.
