"""Shared pytest fixtures for Hearing Aids E2E, Eval, and Benchmark suites."""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Any

import pytest

REPO_ROOT = Path(__file__).resolve().parents[2]
CI_REPORTS_DIR = REPO_ROOT / "ci-reports"


def _find_dotnet() -> str:
    env_dotnet = os.environ.get("DOTNET_EXE")
    if env_dotnet and Path(env_dotnet).exists():
        return env_dotnet
    which = shutil.which("dotnet")
    if which:
        return which
    local_candidate = Path.home() / "AppData" / "Local" / "Microsoft" / "dotnet" / "dotnet.exe"
    if local_candidate.exists():
        return str(local_candidate)
    raise RuntimeError("dotnet executable not found on PATH or in %LOCALAPPDATA%\\Microsoft\\dotnet")


def _locate_or_build_csharp_harness() -> list[str]:
    proj = REPO_ROOT / "windows" / "src" / "HearingAids.E2EHarness" / "HearingAids.E2EHarness.csproj"
    bin_dir = REPO_ROOT / "windows" / "src" / "HearingAids.E2EHarness" / "bin" / "Release" / "net8.0"
    exe_path = bin_dir / ("HearingAids.E2EHarness.exe" if sys.platform == "win32" else "HearingAids.E2EHarness")
    dll_path = bin_dir / "HearingAids.E2EHarness.dll"

    if not dll_path.exists():
        dotnet = _find_dotnet()
        subprocess.run(
            [dotnet, "build", str(proj), "-c", "Release", "--verbosity", "minimal"],
            check=True,
            cwd=str(REPO_ROOT),
        )

    # Always invoke via `dotnet <dll>` so user-local SDK installations (without system DOTNET_ROOT) resolve hostfxr cleanly.
    return [_find_dotnet(), str(dll_path)]


def _locate_swift_cli() -> Path | None:
    env_cli = os.environ.get("HEARING_AIDS_SWIFT_CLI")
    if env_cli and Path(env_cli).exists():
        return Path(env_cli)
    for cfg in ("release", "debug"):
        cand = REPO_ROOT / "ios" / "HearingAidsCore" / ".build" / cfg / "HearingAidsCoreCLI"
        if cand.exists():
            return cand
    return None


class EvalBenchmarkRecorder:
    def __init__(self) -> None:
        self.evals: dict[str, Any] = {}
        self.benchmarks: dict[str, Any] = {}

    def record_eval(self, name: str, metrics: dict[str, Any]) -> None:
        self.evals[name] = metrics

    def record_benchmark(self, name: str, metrics: dict[str, Any]) -> None:
        self.benchmarks[name] = metrics

    def flush(self) -> None:
        CI_REPORTS_DIR.mkdir(parents=True, exist_ok=True)
        payload = {
            "platform": sys.platform,
            "commit": os.environ.get("GITHUB_SHA", "local"),
            "runId": os.environ.get("GITHUB_RUN_ID", "local"),
            "evals": self.evals,
            "benchmarks": self.benchmarks,
        }
        report_json = CI_REPORTS_DIR / "eval-benchmark-report.json"
        report_json.write_text(json.dumps(payload, indent=2), encoding="utf-8")

        lines = [
            "### Hearing Aids — Eval & Benchmark Report",
            "",
            "#### Quantitative Evals",
            "| Eval | Key Metrics |",
            "|---|---|",
        ]
        for k, v in self.evals.items():
            compact = ", ".join(f"{mk}={mv}" for mk, mv in v.items())
            lines.append(f"| `{k}` | {compact} |")

        lines += [
            "",
            "#### Performance Benchmarks",
            "| Benchmark | Key Metrics |",
            "|---|---|",
        ]
        for k, v in self.benchmarks.items():
            compact = ", ".join(f"{mk}={mv}" for mk, mv in v.items())
            lines.append(f"| `{k}` | {compact} |")

        md_text = "\n".join(lines) + "\n"
        (CI_REPORTS_DIR / "eval-benchmark-summary.md").write_text(md_text, encoding="utf-8")

        gh_summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if gh_summary:
            with open(gh_summary, "a", encoding="utf-8") as fh:
                fh.write("\n" + md_text)


_RECORDER = EvalBenchmarkRecorder()


@pytest.fixture(scope="session")
def repo_root() -> Path:
    return REPO_ROOT


@pytest.fixture(scope="session")
def csharp_harness_cmd() -> list[str]:
    if shutil.which("dotnet") is None and not (Path.home() / "AppData" / "Local" / "Microsoft" / "dotnet" / "dotnet.exe").exists():
        pytest.skip("dotnet 8 SDK not installed on this runner")
    return _locate_or_build_csharp_harness()


@pytest.fixture(scope="session")
def swift_cli_path() -> Path | None:
    return _locate_swift_cli()


@pytest.fixture(scope="session")
def eval_recorder() -> EvalBenchmarkRecorder:
    return _RECORDER


def pytest_sessionfinish(session: pytest.Session, exitstatus: int) -> None:
    if _RECORDER.evals or _RECORDER.benchmarks:
        _RECORDER.flush()
