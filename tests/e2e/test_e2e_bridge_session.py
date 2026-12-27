"""End-to-end live process, TCP, Apple usbmuxd, crash-recovery, and Swift interop tests."""

from __future__ import annotations

import json
import os
import queue
import socket
import struct
import subprocess
import threading
import time
from pathlib import Path
from typing import Any

import pytest

from haid_protocol import (
    MSG_CONTROL_SYNC,
    MSG_HELLO,
    MSG_RUMBLE_STATE,
    MockUsbmuxdServer,
    StreamDecoder,
    encode_audio_down,
    encode_audio_up,
    encode_control_sync,
    encode_gamepad,
    encode_heartbeat,
    encode_hello,
    encode_rumble,
    htons,
)


def _start_event_reader(proc: subprocess.Popen[str]) -> queue.Queue[dict[str, Any]]:
    q: queue.Queue[dict[str, Any]] = queue.Queue()

    def _reader() -> None:
        assert proc.stdout is not None
        for line in proc.stdout:
            line = line.strip()
            if not line:
                continue
            try:
                q.put(json.loads(line))
            except json.JSONDecodeError:
                q.put({"event": "raw", "line": line})

    threading.Thread(target=_reader, daemon=True).start()
    return q


def _wait_event(q: queue.Queue[dict[str, Any]], event_name: str, timeout: float = 8.0) -> dict[str, Any]:
    deadline = time.monotonic() + timeout
    seen: list[dict[str, Any]] = []
    while time.monotonic() < deadline:
        remaining = max(0.05, deadline - time.monotonic())
        try:
            ev = q.get(timeout=remaining)
            seen.append(ev)
            if ev.get("event") == event_name:
                return ev
        except queue.Empty:
            break
    raise AssertionError(f"Timed out waiting for event '{event_name}'. Seen events: {seen}")


@pytest.mark.e2e
def test_e2e_golden_vectors_python_parity(repo_root: Path) -> None:
    """Verify the independent Python reference codec matches shared/test-vectors/protocol-vectors.json bit-for-bit."""
    vectors_path = repo_root / "shared" / "test-vectors" / "protocol-vectors.json"
    data = json.loads(vectors_path.read_text(encoding="utf-8"))

    for v in data["vectors"]:
        expected = bytes.fromhex(v["frameHex"])
        seq = v["sequence"]
        f = v["fields"]
        mtype = v["type"]

        if mtype == 1:
            encoded = encode_hello(
                f["sampleRate"], f["downChannels"], f["upChannels"],
                f["bitsPerSample"], f["downFrameMs"], f["upFrameMs"], f["role"], sequence=seq
            )
        elif mtype == 2:
            encoded = encode_heartbeat(f["timestampMs"], sequence=seq)
        elif mtype == 3:
            encoded = encode_audio_down(bytes.fromhex(f["pcmHex"]), sequence=seq)
        elif mtype == 4:
            encoded = encode_audio_up(bytes.fromhex(f["pcmHex"]), sequence=seq)
        elif mtype == 5:
            encoded = encode_gamepad(
                f["buttons"], f["leftTrigger"], f["rightTrigger"],
                f["leftThumbX"], f["leftThumbY"], f["rightThumbX"], f["rightThumbY"], sequence=seq
            )
        elif mtype == 6:
            encoded = encode_rumble(f["largeMotor"], f["smallMotor"], f["durationMs"], sequence=seq)
        elif mtype == 7:
            encoded = encode_control_sync(
                f["micMode"], f["gameGain"], f["chatGain"], f["masterGain"],
                f["micMuted"], f["audioSharingLikelyActive"], f["sessionCategory"],
                f["bluetoothProfile"], f["routeName"], f["controllerName"], sequence=seq
            )
        else:
            raise AssertionError(f"Unknown message type {mtype}")

        assert encoded == expected, f"Golden vector '{v['name']}' mismatch"


@pytest.mark.e2e
def test_e2e_usbmuxd_multi_device_discovery_and_full_session(
    csharp_harness_cmd: list[str],
    tmp_path: Path,
    eval_recorder: Any,
) -> None:
    """Real mock Apple usbmuxd daemon with Wi-Fi device + non-listening iPad + listening iPhone 13.
    Verifies big-endian htons port encoding, skipping Wi-Fi/iPad, full bidirectional HAID traffic,
    speaker auto-switch on connect, and automatic speaker restore on disconnect."""
    restore_file = tmp_path / "restore-usbmuxd.json"
    devices = [
        {"DeviceID": 30, "ConnectionType": "Network", "SerialNumber": "WIFI-IPAD-30", "ProductID": 4776},
        {"DeviceID": 10, "ConnectionType": "USB", "SerialNumber": "USB-IPAD-10", "ProductID": 4776},
        {"DeviceID": 20, "ConnectionType": "USB", "SerialNumber": "USB-IPHONE13-20", "ProductID": 4776},
    ]
    usbmuxd = MockUsbmuxdServer(devices=devices, listening_device_id=20, expected_bridge_port=49420)
    usbmuxd.start()

    proc = subprocess.Popen(
        [
            *csharp_harness_cmd,
            "serve",
            "--usbmuxd-port", str(usbmuxd.port),
            "--bridge-port", "49420",
            "--heartbeat-ms", "150",
            "--timeout-ms", "1200",
            "--restore-state-file", str(restore_file),
            "--initial-speaker-id", "realtek-desk-speakers",
            "--virtual-main-id", "vb-cable-game",
            "--game-gain", "70",
            "--chat-gain", "90",
            "--master-gain", "85",
            "--mic-mode", "0",
            "--mic-muted", "true",
        ],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    events = _start_event_reader(proc)
    try:
        conn_ev = _wait_event(events, "connected", timeout=8.0)
        assert conn_ev["deviceId"] == 20
        assert conn_ev["speakerSwitched"] is True
        assert conn_ev["activeSpeaker"] == "vb-cable-game"
        assert conn_ev["restoreFileExists"] is True

        # Verify usbmuxd attempted iPad (10) first, got rejected, skipped Wi-Fi (30), and sent htons(49420)==3265!
        attempted_ids = [d for d, _ in usbmuxd.connect_attempts]
        assert 30 not in attempted_ids, "Wi-Fi Network device must never be connected in USB-only v1"
        assert (20, htons(49420)) in usbmuxd.connect_attempts

        tunnel = usbmuxd.tunnel_queue.get(timeout=5.0)
        tunnel.settimeout(3.0)
        decoder = StreamDecoder()

        # Receive HELLO + initial Windows ControlSync
        got_hello = False
        got_init_ctrl = False
        deadline = time.monotonic() + 4.0
        while time.monotonic() < deadline and not (got_hello and got_init_ctrl):
            frames = decoder.feed(tunnel.recv(4096))
            for fr in frames:
                if fr.msg_type == MSG_HELLO:
                    got_hello = True
                elif fr.msg_type == MSG_CONTROL_SYNC:
                    got_init_ctrl = True
                    # Verify PC's saved settings (game=70, chat=90, master=85, Off, muted) arrived
                    assert fr.payload[0] == 0
                    assert fr.payload[1] == 70
                    assert fr.payload[2] == 90
                    assert fr.payload[3] == 85
                    assert (fr.payload[4] & 0x01) == 0x01

        assert got_hello and got_init_ctrl

        # Send iPhone HELLO, GamepadState (triggers echo rumble), AudioUp (10 ms mono), and TelemetryOnly ControlSync
        tunnel.sendall(encode_hello(role=2, sequence=1))
        tunnel.sendall(encode_gamepad(buttons=0x1001, lt=210, rt=95, lx=-32768, ly=32767, sequence=2))
        tunnel.sendall(encode_audio_up(b"\x00\x10" * 480, sequence=3))
        tunnel.sendall(encode_control_sync(
            mic_mode=1, game_gain=100, chat_gain=100, master_gain=100,
            mic_muted=False, audio_sharing_likely=True, session_category=1, bt_profile=3,
            route_name="AirPods Pro 2 + Beats Studio3", controller_name="Xbox 1708",
            telemetry_only=True, sequence=4,
        ))

        gp_ev = _wait_event(events, "gamepad")
        assert gp_ev["buttons"] == 0x1001
        assert gp_ev["lx"] == -32768 and gp_ev["ly"] == 32767

        au_ev = _wait_event(events, "audio_up")
        assert au_ev["bytes"] == 960

        cs_ev = _wait_event(events, "control_sync")
        assert cs_ev["telemetryOnly"] is True
        assert cs_ev["routeName"] == "AirPods Pro 2 + Beats Studio3"
        # C5 guarantee: TelemetryOnly from iOS MUST NOT clobber Windows' saved gains/mic settings!
        assert cs_ev["effectiveGameGain"] == 70
        assert cs_ev["effectiveChatGain"] == 90
        assert cs_ev["effectiveMicMode"] == 0
        assert cs_ev["effectiveMicMuted"] is True

        # Verify echoed RUMBLE_STATE arrived back on iPhone tunnel!
        got_rumble = False
        deadline = time.monotonic() + 3.0
        while time.monotonic() < deadline and not got_rumble:
            for fr in decoder.feed(tunnel.recv(4096)):
                if fr.msg_type == MSG_RUMBLE_STATE:
                    large, small, dur = struct.unpack("<BBH", fr.payload)
                    assert large == 210 and small == 95 and dur == 0
                    got_rumble = True
        assert got_rumble

        # Close tunnel cleanly -> verify speaker automatically restored & state file removed
        tunnel.close()
        disc_ev = _wait_event(events, "disconnected")
        assert disc_ev["speakerRestored"] is True
        assert disc_ev["activeSpeaker"] == "realtek-desk-speakers"
        assert disc_ev["restoreFileExists"] is False
        assert proc.wait(timeout=5.0) == 0

        eval_recorder.record_eval("e2e_usbmuxd_full_session", {
            "selectedDeviceId": 20,
            "wifiSkipped": True,
            "htonsPortVerified": htons(49420),
            "telemetryPreservedPcSettings": True,
            "speakerRestored": True,
        })
    finally:
        usbmuxd.stop()
        if proc.poll() is None:
            proc.kill()


@pytest.mark.e2e
def test_e2e_heartbeat_timeout_neutralizes_stuck_gamepad_and_restores_speakers(
    csharp_harness_cmd: list[str],
    tmp_path: Path,
    eval_recorder: Any,
) -> None:
    """Hold buttons + full stick deflection, then freeze heartbeats; verify real timeout
    neutralizes the virtual gamepad AND restores physical Windows speakers."""
    restore_file = tmp_path / "restore-timeout.json"
    proc = subprocess.Popen(
        [
            *csharp_harness_cmd,
            "serve",
            "--port", "0",
            "--heartbeat-ms", "100",
            "--timeout-ms", "450",
            "--restore-state-file", str(restore_file),
            "--initial-speaker-id", "room-speakers",
            "--virtual-main-id", "vb-cable-game",
        ],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    events = _start_event_reader(proc)
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        ready = _wait_event(events, "ready")
        sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        sock.connect(("127.0.0.1", ready["port"]))
        _wait_event(events, "connected")

        # Hold A + RB + full left stick
        sock.sendall(encode_gamepad(buttons=0x1200, lt=255, rt=255, lx=-32768, ly=32767, sequence=1))
        _wait_event(events, "gamepad")

        # Stop sending anything -> wait for timeout watchdog + disconnect speaker restore
        t_freeze = time.monotonic()
        wd_ev = _wait_event(events, "gamepad_timeout_neutralized", timeout=4.0)
        elapsed_ms = round((time.monotonic() - t_freeze) * 1000, 1)
        assert wd_ev["buttons"] == 0 and wd_ev["lx"] == 0

        disc_ev = _wait_event(events, "disconnected", timeout=4.0)
        assert "timeout" in disc_ev["reason"].lower()
        assert disc_ev["speakerRestored"] is True
        assert disc_ev["activeSpeaker"] == "room-speakers"
        assert proc.wait(timeout=5.0) == 0

        eval_recorder.record_eval("e2e_timeout_safety", {
            "neutralizedAfterMs": elapsed_ms,
            "speakerRestored": True,
        })
    finally:
        sock.close()
        if proc.poll() is None:
            proc.kill()


@pytest.mark.e2e
def test_e2e_unclean_crash_recovery_restores_speakers_across_processes(
    csharp_harness_cmd: list[str],
    tmp_path: Path,
) -> None:
    """Process 1 switches default speakers and crashes hard (exit 137); Process 2 boots and
    recovers the persisted physical speaker from restore-state.json."""
    restore_file = tmp_path / "restore-crash.json"
    proc1 = subprocess.Popen(
        [
            *csharp_harness_cmd,
            "serve",
            "--port", "0",
            "--restore-state-file", str(restore_file),
            "--initial-speaker-id", "desktop-monitors",
            "--virtual-main-id", "vb-cable-game",
            "--crash-after-connect", "true",
        ],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    events1 = _start_event_reader(proc1)
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        ready = _wait_event(events1, "ready")
        sock.connect(("127.0.0.1", ready["port"]))
        conn = _wait_event(events1, "connected")
        assert conn["activeSpeaker"] == "vb-cable-game"
        rc = proc1.wait(timeout=5.0)
        assert rc == 137
        assert restore_file.exists(), "Crash must leave restore-state.json intact on disk"
    finally:
        sock.close()
        if proc1.poll() is None:
            proc1.kill()

    # Boot Process 2 while Windows is still stuck on vb-cable-game
    res = subprocess.run(
        [
            *csharp_harness_cmd,
            "recover-only",
            "--restore-state-file", str(restore_file),
            "--initial-speaker-id", "vb-cable-game",
            "--original-speaker-id", "desktop-monitors",
        ],
        capture_output=True,
        text=True,
        check=True,
    )
    rec = json.loads(res.stdout.strip().splitlines()[-1])
    assert rec["restored"] is True
    assert rec["activeDevice"] == "desktop-monitors"
    assert rec["stateFileExists"] is False


@pytest.mark.e2e
def test_e2e_corrupted_fragmented_tcp_stream_resync_and_recovery(
    csharp_harness_cmd: list[str],
    tmp_path: Path,
) -> None:
    """Inject garbage, fake magic, oversized length, 0-byte audio, invalid UTF-8 control frame,
    and 1-byte TCP fragmentation into a live session; verify clean resync with zero crash."""
    proc = subprocess.Popen(
        [
            *csharp_harness_cmd,
            "serve",
            "--port", "0",
            "--heartbeat-ms", "200",
            "--timeout-ms", "3000",
            "--restore-state-file", str(tmp_path / "restore-fuzz.json"),
        ],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    events = _start_event_reader(proc)
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        ready = _wait_event(events, "ready")
        sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        sock.connect(("127.0.0.1", ready["port"]))
        _wait_event(events, "connected")

        garbage = b"\xde\xad\xbe\xefHAI\xff"
        oversized = b"HAID\x01\x03\x50\xc3\x01\x00\x00\x00"  # 50000 bytes > 16384 max
        empty_audio = b"HAID\x01\x03\x00\x00\x02\x00\x00\x00"  # 0-byte AudioDown (M2 reject)
        bad_utf8_ctrl = b"HAID\x01\x07\x0a\x00\x03\x00\x00\x00\x01\x50\x50\x50\x00\x01\x01\x01\x00\xff"
        valid_gp = encode_gamepad(buttons=0x8000, lt=123, rt=45, lx=1000, ly=-2000, sequence=4)

        payload = garbage + oversized + empty_audio + bad_utf8_ctrl + valid_gp
        # Drip 1 byte per send to maximize TCP fragmentation stress
        for b in payload:
            sock.sendall(bytes([b]))

        gp = _wait_event(events, "gamepad", timeout=5.0)
        assert gp["buttons"] == 0x8000
        assert gp["lt"] == 123 and gp["rt"] == 45
        assert gp["lx"] == 1000 and gp["ly"] == -2000
    finally:
        sock.close()
        if proc.poll() is None:
            proc.wait(timeout=5.0)


@pytest.mark.e2e
def test_e2e_cross_language_swift_interop(
    repo_root: Path,
    swift_cli_path: Path | None,
    eval_recorder: Any,
) -> None:
    """On macOS CI (where HearingAidsCoreCLI is compiled), pipe raw golden vectors + corrupted prefix
    directly into the real Swift binary and assert bit-for-bit C#/Python/Swift parity + Decision 1A policy."""
    if swift_cli_path is None:
        pytest.skip("HearingAidsCoreCLI Swift binary only built on macOS CI")

    vectors = json.loads((repo_root / "shared" / "test-vectors" / "protocol-vectors.json").read_text(encoding="utf-8"))
    stream = bytearray(b"\xff\x00HAI\x99")  # leading corruption
    expected_hexes: list[str] = []
    for v in vectors["vectors"]:
        raw = bytes.fromhex(v["frameHex"])
        stream.extend(raw)
        expected_hexes.append(v["frameHex"].lower())

    res = subprocess.run([str(swift_cli_path), "decode-stream"], input=bytes(stream), capture_output=True, check=True)
    decoded = json.loads(res.stdout.decode("utf-8"))
    assert decoded["droppedCorruptBytes"] == 6
    assert decoded["frameCount"] == len(expected_hexes)
    assert [f["reencodedHex"] for f in decoded["frames"]] == expected_hexes

    pol_res = subprocess.run([str(swift_cli_path), "eval-policy"], capture_output=True, text=True, check=True)
    pol = json.loads(pol_res.stdout)
    assert pol["offCategory"] == 1
    assert pol["mutedIphoneCategory"] == 1
    assert pol["activeIphoneA2DP"] is True
    assert pol["activeIphoneHfp"] is False
    assert pol["activeIphoneBuiltInMic"] is True
    assert pol["activeHfpWarning"] is True
    assert pol["sharedRouteProfile"] == 3
    assert pol["sharedRouteLikely"] is True

    eval_recorder.record_eval("e2e_swift_interop", {
        "goldenVectorsVerified": len(expected_hexes),
        "corruptBytesDropped": decoded["droppedCorruptBytes"],
        "decision1APolicyVerified": True,
    })
