"""Hands over to the native Windows agent.

The PC agent is now two native programs, so no Python console window ever shows up:

``cs2mmt-agent.exe``   the resident launcher (C, no window): asks the controllers for jobs, keeps
                       the tool up to date and shuts the PC down afterwards (winagent/launcher).
``cs2mmt-worker.exe``  runs one job: build, Claude fix, smoke test, publish (C#, winagent/worker).

An older log-on task still starts ``python -m cs2mmt agent run``; this module copies the launcher
to %LOCALAPPDATA%\\cs2mmt and starts it without a window, then exits. Running
deploy/windows/install.ps1 again points the task at the launcher directly.
"""

from __future__ import annotations

import os
import shutil
import subprocess
import sys
from pathlib import Path
from typing import List, Optional

__all__ = ["main_agent", "launcher_path", "worker_path"]

ROOT = Path(__file__).resolve().parents[2]


def _base() -> Path:
    return Path(os.environ.get("LOCALAPPDATA") or Path.home()) / "cs2mmt"


def launcher_path() -> Path:
    return _base() / "cs2mmt-agent.exe"


def worker_path() -> Path:
    return _base() / "worker" / "cs2mmt-worker.exe"


def _install_launcher() -> Optional[Path]:
    src = ROOT / "winagent" / "bin" / "cs2mmt-agent.exe"
    dest = launcher_path()
    if not src.is_file():
        return dest if dest.is_file() else None
    try:
        if not dest.is_file() or dest.read_bytes() != src.read_bytes():
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(src, dest)
    except OSError:
        if not dest.is_file():
            return None
    return dest


def _hidden() -> dict:
    if os.name != "nt":
        return {}
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000) | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0x200)
    return {"creationflags": flags, "close_fds": True}


def main_agent(config_path: str, mode: str, no_update: bool = False) -> int:
    config = str(Path(config_path).resolve())
    if os.name != "nt":
        print("The PC agent runs on Windows (winagent/bin/cs2mmt-agent.exe).", file=sys.stderr)
        return 2
    if mode == "selftest":
        worker = worker_path()
        if not worker.is_file():
            print("[FAIL] worker  %s not found: run deploy\\windows\\install.ps1" % worker)
            return 1
        return subprocess.call([str(worker), "selftest", "--config", config])
    exe = _install_launcher()
    if exe is None:
        print("cs2mmt-agent.exe not found: run deploy\\windows\\install.ps1", file=sys.stderr)
        return 1
    argv: List[str] = [str(exe), "run", "--config", config, "--mode", mode, "--no-update"]
    subprocess.Popen(argv, cwd=str(ROOT), stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, **_hidden())
    return 0
