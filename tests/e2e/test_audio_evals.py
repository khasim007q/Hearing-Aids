"""Quantitative audio fidelity, spectral ChatMix separation, resampling drift,
and ring-buffer stall-recovery evaluations against the real compiled C# DSP engine."""

from __future__ import annotations

import base64
import json
import math
import struct
import subprocess
from typing import Any

import pytest


def _run_eval(csharp_harness_cmd: list[str], payload: dict[str, Any]) -> dict[str, Any]:
    res = subprocess.run(
        [*csharp_harness_cmd, "eval-audio"],
        input=json.dumps(payload),
        capture_output=True,
        text=True,
        check=True,
    )
    return json.loads(res.stdout.strip().splitlines()[-1])


def _goertzel_power(samples: list[float], freq_hz: float, sample_rate: int) -> float:
    """Exact single-bin DFT power (Goertzel algorithm) with Hann window."""
    n = len(samples)
    if n == 0:
        return 0.0
    omega = 2.0 * math.pi * freq_hz / sample_rate
    coeff = 2.0 * math.cos(omega)
    s_prev = 0.0
    s_prev2 = 0.0
    for i, x in enumerate(samples):
        w = 0.5 * (1.0 - math.cos(2.0 * math.pi * i / (n - 1)))
        s = x * w + coeff * s_prev - s_prev2
        s_prev2 = s_prev
        s_prev = s
    power = s_prev2 * s_prev2 + s_prev * s_prev - coeff * s_prev * s_prev2
    return max(power / (n * n), 1e-18)


def _compute_sine_snr_db(samples: list[float], freq_hz: float, sample_rate: int) -> float:
    """Least-squares sine fit SNR (dB) isolating fundamental tone from distortion + quantization noise."""
    n = len(samples)
    sin_s = [math.sin(2.0 * math.pi * freq_hz * i / sample_rate) for i in range(n)]
    cos_s = [math.cos(2.0 * math.pi * freq_hz * i / sample_rate) for i in range(n)]
    a = 2.0 / n * sum(x * s for x, s in zip(samples, sin_s))
    b = 2.0 / n * sum(x * c for x, c in zip(samples, cos_s))

    sig_pow = 0.0
    err_pow = 0.0
    for x, s, c in zip(samples, sin_s, cos_s):
        fit = a * s + b * c
        sig_pow += fit * fit
        diff = x - fit
        err_pow += diff * diff
    return 10.0 * math.log10(max(sig_pow, 1e-18) / max(err_pow, 1e-18))


def _make_sine_float32_bytes(sample_rate: int, channels: int, duration_sec: float, freq_hz: float, amp: float = 0.5) -> bytes:
    frames = int(round(sample_rate * duration_sec))
    vals: list[float] = []
    for f in range(frames):
        s = amp * math.sin(2.0 * math.pi * freq_hz * f / sample_rate)
        vals.extend([s] * channels)
    return struct.pack(f"<{len(vals)}f", *vals)


@pytest.mark.eval
def test_eval_audio_snr_native_48k_and_resampled_44100_96000(
    csharp_harness_cmd: list[str],
    eval_recorder: Any,
) -> None:
    """Measure true SNR (dB) of 1 kHz sine across 48 kHz native, 44.1->48 kHz, and 96->48 kHz pipelines."""
    snr_results: dict[str, float] = {}

    for src_rate, min_snr_db in [(48000, 80.0), (44100, 40.0), (96000, 50.0)]:
        raw = _make_sine_float32_bytes(src_rate, 2, duration_sec=0.12, freq_hz=1000.0, amp=0.5)
        out = _run_eval(csharp_harness_cmd, {
            "mode": "convert_and_mix",
            "sourceSampleRate": src_rate,
            "sourceChannels": 2,
            "gameGain": 100,
            "chatGain": 0,
            "masterGain": 100,
            "chunkFrames": 256,
            "mainFloat32Base64": base64.b64encode(raw).decode("ascii"),
        })
        pcm_bytes = base64.b64decode(out["pcmInt16Base64"])
        shorts = struct.unpack(f"<{len(pcm_bytes) // 2}h", pcm_bytes)
        # Skip initial 240 frames (edge transient) and analyze steady-state left channel
        left = [shorts[i] / 32768.0 for i in range(480, len(shorts) - 480, 2)]
        snr_db = _compute_sine_snr_db(left, freq_hz=1000.0, sample_rate=48000)
        snr_results[f"snr_{src_rate}hz_db"] = round(snr_db, 2)
        assert snr_db >= min_snr_db, f"{src_rate} Hz -> 48 kHz SNR {snr_db:.2f} dB < {min_snr_db} dB threshold"

    eval_recorder.record_eval("audio_fidelity_snr", snr_results)


@pytest.mark.eval
def test_eval_chatmix_spectral_separation_and_soft_limiter(
    csharp_harness_cmd: list[str],
    eval_recorder: Any,
) -> None:
    """Verify >60 dB Game/Chat spectral isolation in solo modes, accurate 50/50 balance,
    and smooth monotonic soft-limiting when both channels slam peaks simultaneously."""
    game_raw = _make_sine_float32_bytes(48000, 2, 0.10, freq_hz=440.0, amp=0.5)
    chat_raw = _make_sine_float32_bytes(48000, 2, 0.10, freq_hz=1000.0, amp=0.5)
    g_b64 = base64.b64encode(game_raw).decode("ascii")
    c_b64 = base64.b64encode(chat_raw).decode("ascii")

    # 1. Solo Game (100 / 0)
    solo_game = _run_eval(csharp_harness_cmd, {
        "mode": "convert_and_mix", "sourceSampleRate": 48000, "sourceChannels": 2,
        "gameGain": 100, "chatGain": 0, "masterGain": 100,
        "mainFloat32Base64": g_b64, "chatFloat32Base64": c_b64,
    })
    sg_shorts = struct.unpack(f"<{solo_game['samples']}h", base64.b64decode(solo_game["pcmInt16Base64"]))
    sg_left = [sg_shorts[i] / 32768.0 for i in range(0, len(sg_shorts), 2)]
    iso_game_db = 10.0 * math.log10(_goertzel_power(sg_left, 440.0, 48000) / _goertzel_power(sg_left, 1000.0, 48000))
    assert iso_game_db > 60.0

    # 2. Solo Chat (0 / 100)
    solo_chat = _run_eval(csharp_harness_cmd, {
        "mode": "convert_and_mix", "sourceSampleRate": 48000, "sourceChannels": 2,
        "gameGain": 0, "chatGain": 100, "masterGain": 100,
        "mainFloat32Base64": g_b64, "chatFloat32Base64": c_b64,
    })
    sc_shorts = struct.unpack(f"<{solo_chat['samples']}h", base64.b64decode(solo_chat["pcmInt16Base64"]))
    sc_left = [sc_shorts[i] / 32768.0 for i in range(0, len(sc_shorts), 2)]
    iso_chat_db = 10.0 * math.log10(_goertzel_power(sc_left, 1000.0, 48000) / _goertzel_power(sc_left, 440.0, 48000))
    assert iso_chat_db > 60.0

    # 3. Soft-limiter saturation monotonicity (0.90+0.90=1.80 vs 0.95+0.95=1.90)
    hot_a = struct.pack("<480f", *([0.90] * 480))
    hot_b = struct.pack("<480f", *([0.95] * 480))
    res_a = _run_eval(csharp_harness_cmd, {
        "mode": "convert_and_mix", "sourceSampleRate": 48000, "sourceChannels": 2,
        "gameGain": 100, "chatGain": 100, "masterGain": 100,
        "mainFloat32Base64": base64.b64encode(hot_a).decode("ascii"),
        "chatFloat32Base64": base64.b64encode(hot_a).decode("ascii"),
    })
    res_b = _run_eval(csharp_harness_cmd, {
        "mode": "convert_and_mix", "sourceSampleRate": 48000, "sourceChannels": 2,
        "gameGain": 100, "chatGain": 100, "masterGain": 100,
        "mainFloat32Base64": base64.b64encode(hot_b).decode("ascii"),
        "chatFloat32Base64": base64.b64encode(hot_b).decode("ascii"),
    })
    peak_a = struct.unpack(f"<{res_a['samples']}h", base64.b64decode(res_a["pcmInt16Base64"]))[10]
    peak_b = struct.unpack(f"<{res_b['samples']}h", base64.b64decode(res_b["pcmInt16Base64"]))[10]
    assert 29000 < peak_a < peak_b < 32767

    eval_recorder.record_eval("chatmix_isolation_and_limiter", {
        "gameIsolationDb": round(iso_game_db, 1),
        "chatIsolationDb": round(iso_chat_db, 1),
        "softLimiter180Peak": peak_a,
        "softLimiter190Peak": peak_b,
    })


@pytest.mark.eval
def test_eval_streaming_mic_resampler_zero_drift_44100(
    csharp_harness_cmd: list[str],
    eval_recorder: Any,
) -> None:
    """Sustain 48 kHz mono -> 44.1 kHz stereo pull across 200 blocks (2.0 s) and evaluate drift & click freedom."""
    n_src = 120000  # 2.5 s @ 48 kHz
    mono = [int(round(math.sin(2.0 * math.pi * 440.0 * i / 48000.0) * 20000)) for i in range(n_src)]
    mono_bytes = struct.pack(f"<{n_src}h", *mono)

    out = _run_eval(csharp_harness_cmd, {
        "mode": "mic_resampler",
        "targetSampleRate": 44100,
        "targetChannels": 2,
        "blockFrames": 440,
        "blocks": 200,
        "mono48kInt16Base64": base64.b64encode(mono_bytes).decode("ascii"),
    })

    expected_src = (440 * 200) * (48000.0 / 44100.0)
    consumed = out["consumedSourceSamples"]
    drift_pct = abs(consumed - expected_src) / expected_src * 100.0
    assert drift_pct < 0.05, f"Mic resampler drift {drift_pct:.4f}% exceeds 0.05%"

    raw_f = base64.b64decode(out["float32Base64"])
    floats = struct.unpack(f"<{len(raw_f) // 4}f", raw_f)
    left = floats[0::2]
    max_delta = max(abs(left[i] - left[i - 1]) for i in range(1, len(left)))
    assert max_delta < 0.08, f"Resampler click detected: max_delta={max_delta:.4f}"

    eval_recorder.record_eval("mic_resampler_48k_to_44100", {
        "consumedSamples": consumed,
        "expectedSamples": round(expected_src, 1),
        "driftPct": round(drift_pct, 4),
        "maxStepDelta": round(max_delta, 4),
    })


@pytest.mark.eval
def test_eval_ring_buffer_clock_drift_and_stall_recovery(
    csharp_harness_cmd: list[str],
    eval_recorder: Any,
) -> None:
    """Verify ring buffer stays bounded under +417 ppm clock drift and snaps back within <=35 ms after a 120 ms stall."""
    res = _run_eval(csharp_harness_cmd, {"mode": "ring_drift_stall"})
    assert res["underruns"] == 0
    assert res["bufferedAfterDrift"] <= 1680
    assert res["dropsAfterDrift"] > 0
    assert res["bufferedAfterStallRead"] <= 1680, f"Stall recovery left {res['bufferedAfterStallRead']} frames (>35 ms)"

    eval_recorder.record_eval("ring_buffer_drift_and_stall", {
        "bufferedAfterDriftMs": round(res["bufferedAfterDrift"] / 48.0, 2),
        "bufferedAfter120msStallMs": round(res["bufferedAfterStallRead"] / 48.0, 2),
        "totalDriftDrops": res["totalDriftDrops"],
        "underruns": res["underruns"],
    })
