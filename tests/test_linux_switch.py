"""The Linux boot switch (linuxswitch/, C): run the real binary against fake system commands
(efibootmgr, systemctl, loginctl, wall, grub-reboot) and a fake controller."""

import json
import os
import shutil
import subprocess
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
pytestmark = pytest.mark.skipif(shutil.which("cc") is None or shutil.which("make") is None, reason="needs a C compiler")

EFI_WITH_WINDOWS = """BootCurrent: 0001
Timeout: 1 seconds
BootOrder: 0001,0003,0000
Boot0000* UEFI OS	HD(1,GPT,abc,0x800,0x100000)/File(\\EFI\\BOOT\\BOOTX64.EFI)
Boot0001* debian	HD(1,GPT,abc,0x800,0x100000)/File(\\EFI\\debian\\shimx64.efi)
Boot0003* Windows Boot Manager	HD(2,GPT,def,0x1000,0x32000)/File(\\EFI\\Microsoft\\Boot\\bootmgfw.efi)57494e444f5753
"""
EFI_WITHOUT = "BootCurrent: 0001\nBoot0001* debian\tHD(1)/File(x)\n"
GRUB_CFG = """
menuentry 'Debian GNU/Linux' --class debian {
    linux /vmlinuz
}
submenu 'Advanced options for Debian' {
    menuentry 'Windows inside a submenu' { }
}
menuentry 'Windows Boot Manager (on /dev/nvme0n1p1)' --class windows --class os $menuentry_id_option 'osprober-efi-ABCD' {
    chainloader /EFI/Microsoft/Boot/bootmgfw.efi
}
"""


@pytest.fixture(scope="session")
def binary():
    r = subprocess.run(["make", "-C", str(ROOT / "linuxswitch"), "-s"], capture_output=True, text=True)
    assert r.returncode == 0, r.stdout + r.stderr
    return ROOT / "linuxswitch" / "bin" / "cs2mmt-linux-switch"


class Controller:
    def __init__(self):
        self.decision = {"action": "none"}
        self.seen = []
        outer = self

        class H(BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass

            def do_GET(self):
                outer.seen.append((self.path, self.headers.get("Authorization")))
                if self.headers.get("Authorization") != "Bearer secret-token-123":
                    self.send_response(401)
                    self.end_headers()
                    return
                body = json.dumps({"ok": True} if self.path.startswith("/api/v1/health") else outer.decision).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), H)
        self.port = self.server.server_address[1]
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def close(self):
        self.server.shutdown()


@pytest.fixture
def world(tmp_path, binary):
    ctl = Controller()
    bin_dir = tmp_path / "fakebin"
    bin_dir.mkdir()
    calls = tmp_path / "calls.log"
    efi_out = tmp_path / "efibootmgr.out"
    efi_out.write_text(EFI_WITH_WINDOWS)
    sessions = tmp_path / "sessions"
    sessions.write_text("")

    def fake(name, body):
        p = bin_dir / name
        p.write_text("#!/bin/sh\necho \"%s $*\" >> '%s'\n%s\n" % (name, calls, body))
        p.chmod(0o755)

    fake("efibootmgr", "[ $# -eq 0 ] && cat '%s'\nexit 0" % efi_out)
    fake("systemctl", "exit 0")
    fake("wall", "exit 0")
    fake("grub-reboot", "exit 0")
    fake("loginctl", "if [ \"$1\" = list-sessions ]; then cat '%s'; else printf 'Class=user\\nState=active\\nIdleHint=no\\n'; fi" % sessions)
    efi_dir = tmp_path / "efi"
    efi_dir.mkdir()
    grub = tmp_path / "grub.cfg"
    default_grub = tmp_path / "default-grub"
    default_grub.write_text("GRUB_DEFAULT=0\n")
    env = dict(os.environ, PATH="%s:/usr/bin:/bin" % bin_dir, CS2MMT_EFI_DIR=str(efi_dir), CS2MMT_GRUB_CFGS=str(grub),
               CS2MMT_DEFAULT_GRUB=str(default_grub), CS2MMT_CANCEL_FILE=str(tmp_path / "cancel"), CS2MMT_MAX_SLEEP="0.05",
               TMPDIR=str(tmp_path))

    def config(url=None, **linux):
        lin = {"method": "auto", "target": "Windows Boot Manager", "grace_seconds": 0, "network_wait_seconds": 0,
               "state_dir": str(tmp_path / "state")}
        lin.update(linux)
        text = '[[controllers]]\nid = "nas"\nurl = "%s"\n\n[linux]\n' % (url or "http://127.0.0.1:%d" % ctl.port)
        for k, v in lin.items():
            text += "%s = %s\n" % (k, json.dumps(v))
        text += '\n[secrets]\napi_token = "secret-token-123"\n'
        path = tmp_path / "agent-linux.toml"
        path.write_text(text)
        return path

    def run(*args, **linux):
        cfg = config(**linux)
        r = subprocess.run([str(binary), "--config", str(cfg)] + list(args), capture_output=True, text=True, env=env, timeout=60)
        return r

    w = {"ctl": ctl, "run": run, "calls": calls, "efi": efi_out, "efi_dir": efi_dir, "grub": grub, "default_grub": default_grub,
         "sessions": sessions, "tmp": tmp_path, "env": env, "config": config, "binary": binary}
    yield w
    ctl.close()


def calls(w):
    return w["calls"].read_text().splitlines() if w["calls"].exists() else []


def test_job_boot_sets_bootnext_and_reboots_once(world):
    world["ctl"].decision = {"action": "windows", "job_id": "j-1"}
    r = world["run"]()
    assert r.returncode == 0, r.stderr
    assert r.stdout.strip() == "rebooting"
    assert "efibootmgr --bootnext 0003" in calls(world)
    assert calls(world)[-1] == "systemctl reboot"
    assert any(c.startswith("wall CS2 Mod Manager: rebooting into Windows") for c in calls(world))
    path, auth = world["ctl"].seen[0]
    assert path.startswith("/api/v1/boot-decision?boot_time=") and auth == "Bearer secret-token-123"
    assert "secret-token-123" not in r.stderr
    # Windows came straight back for the same job: no reboot loop
    assert world["run"]().stdout.strip() == "loop-guard"
    world["ctl"].decision = {"action": "windows", "job_id": "j-2"}
    assert world["run"]().stdout.strip() == "rebooting"


def test_boot_without_a_job_does_nothing(world):
    r = world["run"]()
    assert r.stdout.strip() == "none"
    assert "systemctl reboot" not in calls(world) and not any("bootnext" in c for c in calls(world))


def test_cancel_file_and_busy_user(world):
    world["ctl"].decision = {"action": "windows", "job_id": "j-1"}
    (world["tmp"] / "cancel").write_text("")
    assert world["run"]().stdout.strip() == "cancelled"
    (world["tmp"] / "cancel").unlink()
    world["sessions"].write_text("  3 1000 owner seat0 tty2\n")
    r = world["run"]("--watch")
    assert r.stdout.strip() == "busy"
    assert "force=1" in world["ctl"].seen[-1][0]
    world["sessions"].write_text("")
    assert world["run"]("--watch").stdout.strip() == "rebooting"


def test_unattended_boot_powers_off(world):
    world["ctl"].decision = {"action": "none", "unattended": True}
    assert world["run"](idle_shutdown_minutes=1).stdout.strip() == "poweroff"
    assert calls(world)[-1] == "systemctl poweroff"


def test_falls_back_to_grub_and_reports(world):
    world["efi"].write_text(EFI_WITHOUT)
    world["grub"].write_text(GRUB_CFG)
    out = world["run"]("--check").stdout
    assert "감지 결과: grub-reboot → 'Windows Boot Manager (on /dev/nvme0n1p1)'" in out  # not the one in the submenu
    assert "GRUB_DEFAULT=saved" in out and "컨트롤러 응답: nas" in out
    world["default_grub"].write_text('GRUB_DEFAULT="saved"\n')
    world["efi_dir"].rmdir()
    out = world["run"]("--check").stdout
    assert "레거시 BIOS" in out and "주의" not in out
    world["ctl"].decision = {"action": "windows", "job_id": "j-1"}
    assert world["run"]().stdout.strip() == "rebooting"
    assert "grub-reboot Windows Boot Manager (on /dev/nvme0n1p1)" in calls(world)


def test_clear_errors(world):
    world["efi"].write_text(EFI_WITHOUT)
    out = world["run"]("--check").stdout
    assert "감지 실패" in out and "OS_PROBER" in out
    world["efi"].write_text(EFI_WITH_WINDOWS)
    world["ctl"].decision = {"action": "windows", "job_id": "j-1"}
    r = world["run"](method="efibootmgr", target="Fedora")
    assert r.returncode == 1 and r.stdout.strip() == "error" and "no UEFI entry matches 'Fedora'" in r.stderr
    assert "systemctl reboot" not in calls(world)


@pytest.mark.skipif(shutil.which("curl") is None, reason="needs curl")
def test_host_names_go_through_curl(world):
    world["ctl"].decision = {"action": "windows", "job_id": "j-9"}
    cfg = world["config"](url="http://localhost:%d/" % world["ctl"].port)
    r = subprocess.run([str(world["binary"]), "--config", str(cfg)], capture_output=True, text=True, env=world["env"], timeout=60)
    assert r.stdout.strip() == "rebooting", r.stderr
