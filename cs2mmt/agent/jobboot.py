"""Automatic Windows sign-in only for boots the tool asked for.

The PC is the owner's everyday computer: normally Windows asks for the PIN as usual and the
automatic sign-in stays off. When a controller wakes the PC for a job:

1. Linux (``linux_switch``) writes a one-time marker on the EFI system partition, which both
   systems can read, sets the one-time boot entry and reboots into Windows.
2. At Windows start-up a SYSTEM task (``cs2mmt autologon boot-check``) finds the marker, deletes
   it, turns the automatic sign-in on (``AutoAdminLogon``) and restarts once, because the
   sign-in screen is already up by the time a start-up task runs.
   Before restarting it sets the firmware's one-time boot to Windows again (the normal first
   boot entry is GRUB, which would send the restart to Linux).
3. Windows signs in by itself; the agent's log-on task turns the automatic sign-in off again
   (``disarm_if_armed``) before doing anything else.

The password stays where Sysinternals Autologon stored it (an LSA secret); only the
``AutoAdminLogon`` switch is turned on and off. Safety nets: Linux deletes any leftover marker
at every boot, a marker older than ``MARKER_MAX_AGE_S`` is ignored, and a start-up that finds the
switch still on long after it was armed (the sign-in failed) turns it off.
"""

from __future__ import annotations

import contextlib
import json
import logging
import os
import string
import time
from pathlib import Path
from typing import Any, Callable, Dict, Iterator, Optional

from ..common import proc

__all__ = ["MARKER_REL", "write_marker", "clear_marker", "read_marker", "marker_is_fresh", "find_esp",
           "boot_check", "disarm_if_armed", "autologon_status", "WinlogonRegistry"]

log = logging.getLogger("cs2mmt.jobboot")

MARKER_REL = Path("EFI") / "cs2mmt" / "job-boot.json"
# Wide on purpose: Linux and Windows may disagree about the hardware clock by the time zone offset.
MARKER_MAX_AGE_S = 12 * 3600
# The restart after arming takes a minute or two; past this the sign-in evidently failed.
ARM_GRACE_S = 20 * 60
ESP_CANDIDATES = ("/boot/efi", "/efi", "/boot")


# ---------------------------------------------------------------- the marker (both systems)
def find_esp(configured: Optional[str] = None, candidates=ESP_CANDIDATES) -> Optional[Path]:
    """The mounted EFI system partition on Linux (the folder that holds ``EFI/``)."""
    for c in ([configured] if configured else []) + list(candidates):
        p = Path(c)
        if (p / "EFI").is_dir():
            return p
    return None


def write_marker(esp: Path, job_id: str, now: Optional[float] = None) -> Path:
    path = esp / MARKER_REL
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps({"at": now if now is not None else time.time(), "job": job_id}), encoding="utf-8")
    os.replace(tmp, path)
    return path


def read_marker(esp: Path) -> Optional[Dict[str, Any]]:
    path = esp / MARKER_REL
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return None
    except (OSError, ValueError):
        return {"at": 0, "job": "", "unreadable": True}
    return data if isinstance(data, dict) else {"at": 0, "job": "", "unreadable": True}


def clear_marker(esp: Path) -> bool:
    try:
        (esp / MARKER_REL).unlink()
        return True
    except FileNotFoundError:
        return False


def marker_is_fresh(marker: Optional[Dict[str, Any]], now: float, max_age_s: float = MARKER_MAX_AGE_S) -> bool:
    if not marker or marker.get("unreadable"):
        return False
    try:
        at = float(marker.get("at", 0))
    except (TypeError, ValueError):
        return False
    return abs(now - at) <= max_age_s


# ---------------------------------------------------------------- Windows side
WINLOGON_KEY = r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"


class WinlogonRegistry:
    """The few Winlogon values the automatic sign-in uses (HKLM, 64-bit view)."""

    def get(self, name: str) -> Optional[str]:
        import winreg  # type: ignore

        try:
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, WINLOGON_KEY, 0, winreg.KEY_READ | winreg.KEY_WOW64_64KEY) as k:
                value, _ = winreg.QueryValueEx(k, name)
                return str(value)
        except OSError:
            return None

    def set_autoadminlogon(self, on: bool) -> None:
        import winreg  # type: ignore

        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, WINLOGON_KEY, 0, winreg.KEY_SET_VALUE | winreg.KEY_WOW64_64KEY) as k:
            winreg.SetValueEx(k, "AutoAdminLogon", 0, winreg.REG_SZ, "1" if on else "0")


def _armed_file() -> Path:
    return Path(os.environ.get("ProgramData", r"C:\ProgramData")) / "cs2mmt" / "autologon-armed.json"


@contextlib.contextmanager
def windows_esp(run: Callable[..., proc.ProcResult] = proc.run) -> Iterator[Optional[Path]]:
    """Mounts the EFI system partition on a free drive letter (``mountvol X: /S``) for the block."""
    letter = next((c for c in reversed(string.ascii_uppercase[3:]) if not Path("%s:\\" % c).exists()), None)
    if letter is None:
        yield None
        return
    r = run(["mountvol", "%s:" % letter, "/S"], timeout=30)
    if not r.ok:
        log.warning("could not mount the EFI system partition: %s", r.tail(3))
        yield None
        return
    try:
        yield Path("%s:\\" % letter)
    finally:
        run(["mountvol", "%s:" % letter, "/D"], timeout=30)


def boot_check(esp: Optional[Path], registry: Any, reboot: Callable[[], None], now: Optional[float] = None,
               armed_file: Optional[Path] = None, next_boot_windows: Optional[Callable[[], bool]] = None) -> str:
    """Start-up step. Returns what it did: armed / no-credentials / bootsequence-failed /
    disarmed-stale / armed-waiting / none.

    ``next_boot_windows`` makes the firmware start Windows once more on the restart: the PC's
    normal first boot entry is GRUB (Linux), which would otherwise take the restart."""
    now = time.time() if now is None else now
    armed_file = armed_file or _armed_file()
    marker = read_marker(esp) if esp is not None else None
    if marker is not None and esp is not None:
        clear_marker(esp)  # one use only, fresh or not
    if marker_is_fresh(marker, now):
        if not registry.get("DefaultUserName"):
            log.warning("job boot, but no stored sign-in (run Sysinternals Autologon once and press Enable)")
            return "no-credentials"
        if next_boot_windows is not None and not next_boot_windows():
            log.warning("could not make the next boot Windows again; staying at the sign-in screen")
            return "bootsequence-failed"
        armed_file.parent.mkdir(parents=True, exist_ok=True)
        armed_file.write_text(json.dumps({"at": now, "job": marker.get("job", "")}), encoding="utf-8")
        registry.set_autoadminlogon(True)
        log.info("job boot for %s: automatic sign-in armed, restarting once", marker.get("job"))
        reboot()
        return "armed"
    if armed_file.exists():
        try:
            armed_at = float(json.loads(armed_file.read_text(encoding="utf-8")).get("at", 0))
        except (OSError, ValueError, TypeError):
            armed_at = 0.0
        if now - armed_at > ARM_GRACE_S:
            registry.set_autoadminlogon(False)
            armed_file.unlink()
            log.warning("automatic sign-in was still on from an earlier job boot; turned it off")
            return "disarmed-stale"
        return "armed-waiting"  # the restart right after arming: let it sign in
    return "none"


def disarm_if_armed(registry: Any = None, armed_file: Optional[Path] = None) -> bool:
    """At sign-in: turn the automatic sign-in off again if a job boot armed it."""
    armed_file = armed_file or _armed_file()
    if not armed_file.exists():
        return False
    registry = registry or WinlogonRegistry()
    registry.set_autoadminlogon(False)
    armed_file.unlink()
    log.info("automatic sign-in turned off again after the job boot")
    return True


def autologon_status(registry: Any = None, armed_file: Optional[Path] = None) -> str:
    registry = registry or WinlogonRegistry()
    armed_file = armed_file or _armed_file()
    user = registry.get("DefaultUserName") or ""
    auto = registry.get("AutoAdminLogon") or "0"
    lines = ["저장된 자동 로그인 계정: %s" % (user or "없음 (Sysinternals Autologon에서 Enable 필요)"),
             "지금 자동 로그인: %s" % ("켜짐" if auto == "1" else "꺼짐 (평소 상태, 작업용 부팅 때만 켜짐)")]
    if armed_file.exists():
        lines.append("작업용 부팅으로 켜 둔 상태 (로그인하면 자동으로 꺼짐)")
    return "\n".join(lines)


def main(action: str) -> int:
    """``cs2mmt autologon boot-check|disarm|status`` (Windows, as administrator or SYSTEM)."""
    from ..common.log import setup_logging

    log_dir = Path(os.environ.get("ProgramData", r"C:\ProgramData")) / "cs2mmt"
    log_dir.mkdir(parents=True, exist_ok=True)
    setup_logging(log_dir / "boot-check.log", "INFO", [])
    registry = WinlogonRegistry()
    if action == "boot-check":
        def next_boot_windows() -> bool:
            # The firmware's one-time boot (BootNext) to Windows Boot Manager, like efibootmgr
            # --bootnext on the Linux side.
            r = proc.run(["bcdedit", "/set", "{fwbootmgr}", "bootsequence", "{bootmgr}"], timeout=30)
            if not r.ok:
                log.warning("bcdedit bootsequence failed: %s", r.tail(3))
            return r.ok

        def reboot() -> None:
            proc.run(["shutdown", "/r", "/t", "5", "/c", "CS2 Mod Manager: automatic sign-in for a job"], timeout=30)

        with windows_esp() as esp:
            print(boot_check(esp, registry, reboot, next_boot_windows=next_boot_windows))
        return 0
    if action == "disarm":
        registry.set_autoadminlogon(False)
        try:
            _armed_file().unlink()
        except FileNotFoundError:
            pass
        print(autologon_status(registry))
        return 0
    print(autologon_status(registry))
    return 0
