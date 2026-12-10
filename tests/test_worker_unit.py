"""Runs the C# worker's unit tests (winagent/worker.tests) when the .NET SDK is installed."""

import shutil
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]


@pytest.mark.skipif(shutil.which("dotnet") is None, reason="dotnet not installed")
def test_worker_unit_tests():
    r = subprocess.run(["dotnet", "test", str(ROOT / "winagent" / "worker.tests"), "-c", "Release", "--nologo"],
                       capture_output=True, text=True, timeout=900)
    assert r.returncode == 0, (r.stdout + r.stderr)[-4000:]
