# Hearing Aids (iPhone-to-PC USB Wireless Hub) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build and verify the complete Windows (.NET 8 WPF) + iOS (Swift/SwiftUI) Lightning USB wireless hub for low-latency PC multi-stream audio with Dual-Channel ChatMix, Playback-first Apple Audio Sharing & selectable Mic Mode, Xbox Model 1708 controller + rumble forwarding, automatic crash-safe Windows speaker switching, and GitHub Actions unsigned `.ipa` CI.

**Architecture:** A single multiplexed `TCP_NODELAY` binary stream over Apple `usbmuxd` (`127.0.0.1:27015` → iPhone `127.0.0.1:49420`) connects a C# .NET 8 WPF host (`NAudio` WASAPI + `Nefarius.ViGEm.Client` + `IPolicyConfig`) to a SwiftUI iOS 16+ client (`Network.framework` + `AVAudioEngine` + `GCController` + `CoreHaptics`). Both platforms share an identical framed binary protocol verified via cross-language golden test vectors (`shared/test-vectors/protocol-vectors.json`).

**Tech Stack:** C# / .NET 8 (WPF, xUnit, NAudio, Nefarius.ViGEm.Client), Swift 5.9+ / SwiftUI (iOS 16+, SwiftPM `HearingAidsCore` + XcodeGen `project.yml`), GitHub Actions (`windows-latest` + `macos-15`).

**Spec:** `docs/superpowers/specs/2026-12-26-iphone-pc-bridge-design.md`

---

## Global Constraints

- Target hardware: Windows 10/11 PC (no Bluetooth) + iPhone 13 (free 7-day sideloading) + AirPods Pro 2 + Beats Studio 3 + Xbox One S/X Wireless Controller (Model 1708).
- Zero paid Apple entitlements (`CODE_SIGNING_ALLOWED=NO`, standard APIs only: `Network`, `AVFoundation`, `GameController`, `CoreHaptics`).
- Audio transport format: `AUDIO_DOWN` = 48 kHz stereo 16-bit signed LE PCM, 5 ms frames (240 stereo frames = 960 bytes); `AUDIO_UP` = 48 kHz mono 16-bit signed LE PCM, 10 ms frames (480 samples = 960 bytes).
- Decision 1A (Audio/Mic policy): `MicMode == Off` OR `MicMuted == true` → pure `.playback` (full Audio Sharing + Spatial Audio); `MicMode == iPhoneMic` (unmuted) → `.playAndRecord` + `.allowBluetoothA2DP` (no `.allowBluetooth`) + `preferredInput(.builtInMic)`; `MicMode == HeadphoneHfp` (unmuted) → `.playAndRecord` + `.allowBluetooth`.
- Decision 2A (Windows speaker restore): Auto-switch Windows Default Playback on connect, persist prior physical speaker ID to `%LocalAppData%\HearingAids\restore-state.json`, restore on disconnect/exit/crash recovery, with opt-out toggle.
- Controller safety: `500 ms` heartbeat, `1.5 s` timeout immediately zeros all virtual Xbox controller inputs and stops rumble.
- GitHub Remote: `https://github.com/khasim007q/Hearing-Aids.git` (`main` branch).

## Review Focus

1. **TCP fragmentation, coalescing, and corrupted-stream resync:** Partial 1-byte reads, glued multi-frame reads, bad magic bytes, and oversized payload lengths (`> 65536`) must never crash, hang, or allocate unbounded memory on either C# or Swift.
2. **WASAPI non-48kHz / multi-channel / silent loopback:** Windows loopback endpoints frequently run at 44.1 kHz or 96 kHz, 32-bit float, or 6/8 channels, and stop delivering buffers during silence; the PC mixer must convert/resample accurately and emit steady 5 ms zero-filled frames without drift or harsh clipping.
3. **iOS HFP/built-in mic sample-rate mismatch & real-time thread safety:** HFP mics run at 8 kHz/16 kHz while built-in mics run at 44.1/48 kHz; iOS must resample to 48 kHz mono PCM via `AVAudioConverter`, and the CoreAudio render callback must never block on session reconfiguration locks.
4. **`usbmuxd` big-endian port encoding & reconnect races:** Apple `usbmuxd` requires `PortNumber` in network byte order (`htons`), and `Connect` fails with code 3 while the iOS app isn't listening yet; must convert port bytes accurately and reconnect cleanly without leaking sockets.
5. **Crash-safe speaker restore idempotency & missing-device fallback:** Reconnecting while already switched must never overwrite `OriginalDeviceId` with the virtual cable ID; restarting after a crash must restore the persisted speaker, and a missing/unplugged prior device must recover gracefully without throwing.

---

### Task 1: Repository Init, Shared Golden Protocol Vectors & C# Binary Protocol (`HearingAids.Core`)

**Files:**
- Create: `.gitignore`
- Create: `shared/test-vectors/protocol-vectors.json`
- Create: `windows/HearingAids.sln`
- Create: `windows/src/HearingAids.Core/HearingAids.Core.csproj`
- Create: `windows/src/HearingAids.Core/Protocol/ProtocolConstants.cs`
- Create: `windows/src/HearingAids.Core/Protocol/PacketModels.cs`
- Create: `windows/src/HearingAids.Core/Protocol/FrameCodec.cs`
- Create: `windows/src/HearingAids.Core/Protocol/UsbmuxdProtocol.cs`
- Create: `windows/tests/HearingAids.Core.Tests/HearingAids.Core.Tests.csproj`
- Create: `windows/tests/HearingAids.Core.Tests/ProtocolCodecTests.cs`
- Create: `windows/tests/HearingAids.Core.Tests/UsbmuxdProtocolTests.cs`

**Interfaces:**
- Produces:
  - Wire header (12 bytes): `[4B Magic "HAID"][1B Version=1][1B MessageType][2B PayloadLength LE][4B Sequence LE]` + payload bytes.
  - `FrameCodec.Encode(BridgeMessage message, uint sequence) -> byte[]`
  - `FrameDecoder.Append(ReadOnlySpan<byte> chunk)` / `TryReadFrame(out BridgeFrame frame) -> bool`
  - `UsbmuxdProtocol.ToNetworkPort(ushort hostPort) -> ushort`, `BuildListenPacket(uint tag)`, `BuildConnectPacket(uint tag, int deviceId, ushort hostPort)`, `TryParsePacket(...)`

- [ ] **Step 1:** Initialize git repo (`main`), add `.gitignore`, scaffold `.NET 8` solution & xUnit project, and create `shared/test-vectors/protocol-vectors.json`.
- [ ] **Step 2:** Write failing tests in `ProtocolCodecTests.cs` (golden vector verification, 1-byte fragmentation, coalesced frames, corrupted magic resync, oversized payload rejection, `ControlSync` UTF-8 & enum bounds) and `UsbmuxdProtocolTests.cs` (big-endian `htons` port `49420 -> 3265`, Listen/Connect plist framing, Attached/Detached/Result parsing).
- [ ] **Step 3:** Run `dotnet test` — verify FAIL (missing types).
- [ ] **Step 4:** Implement `ProtocolConstants`, `PacketModels`, `FrameCodec`, and `UsbmuxdProtocol`.
- [ ] **Step 5:** Run `dotnet test` — verify PASS, then commit.

---

### Task 2: Audio Pipeline Core (`PcmRingBuffer`, `AudioFormatConverter`, `ChatMixEngine`)

**Files:**
- Create: `windows/src/HearingAids.Core/Audio/PcmRingBuffer.cs`
- Create: `windows/src/HearingAids.Core/Audio/AudioFormatConverter.cs`
- Create: `windows/src/HearingAids.Core/Audio/ChatMixEngine.cs`
- Create: `windows/tests/HearingAids.Core.Tests/PcmRingBufferTests.cs`
- Create: `windows/tests/HearingAids.Core.Tests/ChatMixEngineTests.cs`

**Interfaces:**
- Produces:
  - `PcmRingBuffer(int capacityFrames, int channels, int targetFrames, int lowWatermarkFrames, int highWatermarkFrames)`: `Write(ReadOnlySpan<short>)`, `Read(Span<short>)` with drift compensation (gentle 1-frame drop above high watermark / 1-frame hold below low watermark) and fade-out on underrun.
  - `AudioFormatConverter.ConvertToStereo48kFloat(...)` and `ConvertToMono48kInt16(...)` supporting Float32/Int16/Int24/Int32, 1/2/6/8 channels, and arbitrary input sample rates (e.g. 44100/48000/96000 Hz).
  - `ChatMixEngine.MixNextFrame(Span<short> outputInterleavedStereo)` pulling 240 frames from Main & Chat buffers, applying `GameGain`/`ChatGain`/`MasterGain` (0..100), soft-knee limiter above 0.85, and silent zero-fill.

- [ ] **Step 1:** Write failing tests for ring-buffer wrap-around, underrun fade-to-zero, drift drop/repeat, 44.1kHz→48kHz & 6-channel downmix conversion, soft-limiter anti-clipping, and silent-channel steady clocking.
- [ ] **Step 2:** Run `dotnet test` — verify FAIL.
- [ ] **Step 3:** Implement `PcmRingBuffer`, `AudioFormatConverter`, and `ChatMixEngine`.
- [ ] **Step 4:** Run `dotnet test` — verify PASS, then commit.

---

### Task 3: Gamepad Watchdog & Crash-Safe Speaker Restore State Machine

**Files:**
- Create: `windows/src/HearingAids.Core/Controller/GamepadButtons.cs`
- Create: `windows/src/HearingAids.Core/Controller/GamepadWatchdog.cs`
- Create: `windows/src/HearingAids.Core/System/SpeakerRestoreStateMachine.cs`
- Create: `windows/tests/HearingAids.Core.Tests/GamepadWatchdogTests.cs`
- Create: `windows/tests/HearingAids.Core.Tests/SpeakerRestoreTests.cs`

**Interfaces:**
- Produces:
  - `GamepadWatchdog(TimeSpan timeout)` (`1.5 s` default): `OnPacketReceived(GamepadState, DateTimeOffset now)`, `EvaluateTimeout(DateTimeOffset now) -> GamepadResetAction` (neutral gamepad + zero rumble).
  - `SpeakerRestoreStateMachine(IDefaultAudioDeviceController, IRestoreStateStore)`: `RecoverFromPriorCrash()`, `OnBridgeConnected(string virtualMainDeviceId, bool autoSwitchEnabled)`, `OnBridgeDisconnected()`, `OnAppExit()`.

- [ ] **Step 1:** Write failing tests for 1.5 s timeout neutralization, disconnect reset, `short.MinValue` safety, crash-recovery boot restore, double-connect idempotency (never overwriting `OriginalDeviceId` with virtual cable ID), toggle-disabled no-op, and missing-device graceful fallback.
- [ ] **Step 2:** Run `dotnet test` — verify FAIL.
- [ ] **Step 3:** Implement `GamepadButtons`, `GamepadWatchdog`, and `SpeakerRestoreStateMachine`.
- [ ] **Step 4:** Run `dotnet test` — verify PASS, then commit.

---

### Task 4: Windows WPF Application (`HearingAids.Windows`)

**Files:**
- Create: `windows/src/HearingAids.Windows/HearingAids.Windows.csproj`
- Create: `windows/src/HearingAids.Windows/Services/PolicyConfigSwitcher.cs`
- Create: `windows/src/HearingAids.Windows/Services/UsbmuxdClient.cs`
- Create: `windows/src/HearingAids.Windows/Services/WasapiAudioHost.cs`
- Create: `windows/src/HearingAids.Windows/Services/VigemGamepadHost.cs`
- Create: `windows/src/HearingAids.Windows/Services/BridgeSession.cs`
- Create: `windows/src/HearingAids.Windows/Services/SetupDiagnostics.cs`
- Create: `windows/src/HearingAids.Windows/Services/SettingsStore.cs`
- Create: `windows/src/HearingAids.Windows/ViewModels/MainViewModel.cs`
- Create: `windows/src/HearingAids.Windows/MainWindow.xaml` & `.cs`
- Create: `windows/src/HearingAids.Windows/App.xaml` & `.cs`
- Create: `windows/tests/HearingAids.Core.Tests/BridgeLoopbackIntegrationTests.cs`

**Interfaces:**
- Consumes all `HearingAids.Core` components; exposes an end-to-end TCP loopback integration test verifying HELLO, HEARTBEAT, AUDIO_DOWN, AUDIO_UP, GAMEPAD_STATE, RUMBLE_STATE, CONTROL_SYNC, and timeout disconnect.

- [ ] **Step 1:** Write failing TCP loopback protocol integration tests covering full bidirectional session flow and timeout disconnect.
- [ ] **Step 2:** Implement Windows services (`PolicyConfigSwitcher`, `UsbmuxdClient`, `WasapiAudioHost`, `VigemGamepadHost`, `BridgeSession`, `SetupDiagnostics`, `SettingsStore`) and WPF UI (`MainViewModel`, `MainWindow`, `App`).
- [ ] **Step 3:** Run `dotnet build windows/HearingAids.sln -c Release` and `dotnet test windows/HearingAids.sln -c Release` — verify 0 warnings/errors and all tests PASS.
- [ ] **Step 4:** Commit.

---

### Task 5: iOS Core Swift Package (`HearingAidsCore`) & SwiftUI App (`HearingAidsApp`) + XcodeGen + GitHub Actions CI

**Files:**
- Create: `ios/HearingAidsCore/Package.swift`
- Create: `ios/HearingAidsCore/Sources/HearingAidsCore/ProtocolCodec.swift`
- Create: `ios/HearingAidsCore/Sources/HearingAidsCore/PcmRingBuffer.swift`
- Create: `ios/HearingAidsCore/Sources/HearingAidsCore/AudioSessionPolicy.swift`
- Create: `ios/HearingAidsCore/Sources/HearingAidsCore/GamepadMapper.swift`
- Create: `ios/HearingAidsCore/Tests/HearingAidsCoreTests/ProtocolVectorTests.swift`
- Create: `ios/HearingAidsCore/Tests/HearingAidsCoreTests/RingBufferTests.swift`
- Create: `ios/HearingAidsCore/Tests/HearingAidsCoreTests/AudioSessionPolicyTests.swift`
- Create: `ios/HearingAidsCore/Tests/HearingAidsCoreTests/GamepadMapperTests.swift`
- Create: `ios/HearingAidsApp/Info.plist`
- Create: `ios/HearingAidsApp/HearingAidsApp.swift`
- Create: `ios/HearingAidsApp/Bridge/UsbListenerService.swift`
- Create: `ios/HearingAidsApp/Bridge/BridgeCoordinator.swift`
- Create: `ios/HearingAidsApp/Audio/AudioEngineService.swift`
- Create: `ios/HearingAidsApp/Controller/GamepadService.swift`
- Create: `ios/HearingAidsApp/UI/ContentView.swift`
- Create: `ios/HearingAidsApp/UI/GamingModeView.swift`
- Create: `ios/project.yml`
- Create: `.github/workflows/build.yml`
- Create: `README.md`

- [ ] **Step 1:** Implement `HearingAidsCore` Swift Package matching C# wire format bit-for-bit, with Swift XCTests loading `shared/test-vectors/protocol-vectors.json`.
- [ ] **Step 2:** Implement `HearingAidsApp` (USB `NWListener`, serialized `AVAudioEngine` + `AVAudioConverter` input resampler + Decision 1A session transitions, `GCController` + `CHHapticEngine` rumble, SwiftUI main screen + dim OLED-black Gaming Mode).
- [ ] **Step 3:** Create `ios/project.yml` (zero paid entitlements), `.github/workflows/build.yml` (Windows .NET build+test + macOS-15 `swift test` + XcodeGen + unsigned `HearingAids.ipa` artifact), and `README.md`.
- [ ] **Step 4:** Commit.

---

### Task 6: Thorough Bug Audit, Fresh Code Review, Gap Remediation, GitHub CI Verification & Final Report

- [ ] **Step 1:** Push `main` to `https://github.com/khasim007q/Hearing-Aids.git` and monitor GitHub Actions (`windows-latest` + `macos-15` Swift tests + `.ipa` build). Fix any real compiler/test/packaging errors exposed on macOS/Windows runners.
- [ ] **Step 2:** Dispatch a fresh code-reviewer subagent on the full repository diff against the spec and Review Focus to hunt for real bugs, subtle race conditions, protocol mismatches, and gaps.
- [ ] **Step 3:** For every real bug/gap found: write a reproducing test first (verify RED), fix the root cause, verify GREEN, and log it in a structured Bug & Gap Report.
- [ ] **Step 4:** Re-run full local `dotnet test` + `dotnet build -c Release` AND GitHub Actions CI (`windows-latest` + `macos-15` `swift test` + `.ipa` artifact), confirm 100% green, update `.agents/ledger/LEDGER.md`, and present the complete Bug/Gap/Verification report to the user.
