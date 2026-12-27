"""Real-time DSP throughput, codec speed, and live TCP_NODELAY RTT regression benchmarks."""

from __future__ import annotations

import json
import queue
import socket
import statistics
import struct
import subprocess
import threading
import time
from pathlib import Path
from typing import Any

import pytest

from haid_protocol import MSG_HEARTBEAT, StreamDecoder, encode_heartbeat


@pytest.mark.benchmark
def test_benchmark_csharp_dsp_and_codec_realtime_budgets(
    csharp_harness_cmd: list[str],
    eval_recorder: Any,
) -> None:
    """Benchmark C# protocol codec, 5 ms ChatMix DSP, 44.1 kHz mic resampler, and stereo ring buffer
    and enforce strict real-time latency budgets."""
    res = subprocess.run(
        [*csharp_harness_cmd, "bench", "--iterations", "2000"],
        capture_output=True,
        text=True,
        check=True,
    )
    data = json.loads(res.stdout.strip().splitlines()[-1])
    b = data["benchmarks"]

    for name, stats in b.items():
        eval_recorder.record_benchmark(f"csharp_{name}", stats)

    # Hard real-time budget assertions (generous enough for shared CI VMs while catching regressions)
    assert b["chatmix_5ms_frame"]["p99Us"] < 1500.0, f"ChatMix 5ms frame p99 too slow: {b['chatmix_5ms_frame']}"
    assert b["streaming_mic_resampler_44100"]["p99Us"] < 1500.0
    assert b["ring_buffer_stereo_48k"]["p99Us"] < 500.0
    assert b["protocol_codec_audio_down"]["opsPerSec"] > 15000.0


@pytest.mark.benchmark
def test_benchmark_live_tcp_loopback_rtt(
    csharp_harness_cmd: list[str],
    tmp_path: Path,
    eval_recorder: Any,
) -> None:
    """Measure real process-to-process TCP_NODELAY RTT over 250 framed messages.
    Enforces the spec's < 5 ms USB transport latency goal (p95)."""
    proc = subprocess.Popen(
        [
            *csharp_harness_cmd,
            "serve",
            "--port", "0",
            "--heartbeat-ms", "1000",
            "--timeout-ms", "5000",
            "--restore-state-file", str(tmp_path / "restore-bench.json"),
        ],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )

    ev_q: queue.Queue[dict[str, Any]] = queue.Queue()

    def _read_stdout() -> None:
        assert proc.stdout is not None
        for line in proc.stdout:
            line = line.strip()
            if line:
                try:
                    ev_q.put(json.loads(line))
                except json.JSONDecodeError:
                    pass

    threading.Thread(target=_read_stdout, daemon=True).start()

    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    try:
        port = None
        deadline = time.monotonic() + 8.0
        while time.monotonic() < deadline:
            ev = ev_q.get(timeout=5.0)
            if ev.get("event") == "ready":
                port = ev["port"]
                break
        assert port is not None

        sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        sock.settimeout(3.0)
        sock.connect(("127.0.0.1", port))

        decoder = StreamDecoder()
        rtts_ms: list[float] = []

        # Warmup 20 pings, then measure 250 live round-trips
        for seq in range(1, 271):
            marker_ts = 10_000_000 + seq
            t0 = time.perf_counter()
            sock.sendall(encode_heartbeat(marker_ts, sequence=seq))

            matched = False
            while not matched:
                for fr in decoder.feed(sock.recv(4096)):
                    if fr.msg_type == MSG_HEARTBEAT:
                        (echo_ts,) = struct.unpack("<q", fr.payload)
                        if echo_ts == marker_ts:
                            dt_ms = (time.perf_counter() - t0) * 1000.0
                            if seq > 20:
                                rtts_ms.append(dt_ms)
                            matched = True
                            break

        rtts_ms.sort()
        p50 = rtts_ms[int(len(rtts_ms) * 0.50)]
        p95 = rtts_ms[int(len(rtts_ms) * 0.95)]
        p99 = rtts_ms[min(len(rtts_ms) - 1, int(len(rtts_ms) * 0.99))]
        mean = statistics.mean(rtts_ms)

        eval_recorder.record_benchmark("live_tcp_loopback_rtt", {
            "samples": len(rtts_ms),
            "meanMs": round(mean, 3),
            "p50Ms": round(p50, 3),
            "p95Ms": round(p95, 3),
            "p99Ms": round(p99, 3),
        })

        # Spec Goal 1: < 5 ms transport latency
        assert p95 < 5.0, f"TCP_NODELAY loopback p95 RTT {p95:.2f} ms exceeded 5.0 ms spec target"
    finally:
        sock.close()
        if proc.poll() is None:
            proc.wait(timeout=5.0)


@pytest.mark.benchmark
def test_benchmark_swift_realtime_coreaudio_budget(
    swift_cli_path: Path | None,
    eval_recorder: Any,
) -> None:
    """On macOS CI, benchmark Swift zero-alloc CoreAudio RT PcmRingBuffer.readRealtimeFloat (512f)
    and Swift FrameCodec throughput."""
    if swift_cli_path is None:
        pytest.skip("HearingAidsCoreCLI Swift binary only built on macOS CI")

    res = subprocess.run([str(swift_cli_path), "bench", "2000"], capture_output=True, text=True, check=True)
    data = json.loads(res.stdout.strip().splitlines()[-1])
    b = data["benchmarks"]

    for name, stats in b.items():
        eval_recorder.record_benchmark(name, stats)

    # CoreAudio 512-frame callback budget is ~10,666 us; assert p99 < 500 us (< 5% CPU on RT thread)
    assert b["swift_rt_ring_buffer_512f"]["p99Us"] < 500.0
    assert b["swift_protocol_codec_audio_down"]["opsPerSec"] > 10000.0
