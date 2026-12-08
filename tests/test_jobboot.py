"""Automatic Windows sign-in only for job boots (cs2mmt.agent.jobboot + the Linux switch)."""

import json

from cs2mmt.agent import jobboot, linux_switch
from cs2mmt.common import proc
from cs2mmt.common.config import Config


class FakeRegistry:
    def __init__(self, user="khkim"):
        self.values = {"DefaultUserName": user, "AutoAdminLogon": "0"}

    def get(self, name):
        return self.values.get(name) or None

    def set_autoadminlogon(self, on):
        self.values["AutoAdminLogon"] = "1" if on else "0"


def esp_dir(tmp_path):
    esp = tmp_path / "esp"
    (esp / "EFI").mkdir(parents=True)
    return esp


def test_marker_roundtrip_and_freshness(tmp_path):
    esp = esp_dir(tmp_path)
    assert jobboot.find_esp(None, candidates=[str(tmp_path / "nope"), str(esp)]) == esp
    assert jobboot.read_marker(esp) is None
    jobboot.write_marker(esp, "gameupda-1", now=1000.0)
    m = jobboot.read_marker(esp)
    assert m == {"at": 1000.0, "job": "gameupda-1"}
    assert jobboot.marker_is_fresh(m, 1000.0 + 9 * 3600)        # hardware clock off by the KST offset
    assert jobboot.marker_is_fresh(m, 1000.0 - 9 * 3600)
    assert not jobboot.marker_is_fresh(m, 1000.0 + 13 * 3600)   # a leftover from long ago
    assert not jobboot.marker_is_fresh({"unreadable": True}, 1000.0)
    assert jobboot.clear_marker(esp) and not jobboot.clear_marker(esp)


def test_boot_check_arms_once_for_a_job_boot(tmp_path):
    esp, armed = esp_dir(tmp_path), tmp_path / "pd" / "armed.json"
    reg, calls = FakeRegistry(), []
    jobboot.write_marker(esp, "gameupda-1", now=5000.0)
    r = jobboot.boot_check(esp, reg, reboot=lambda: calls.append("reboot"), now=5060.0, armed_file=armed,
                           next_boot_windows=lambda: calls.append("bootnext") or True)
    assert r == "armed" and calls == ["bootnext", "reboot"]
    assert reg.values["AutoAdminLogon"] == "1" and armed.exists() and jobboot.read_marker(esp) is None
    # the restart right after: no marker, armed a minute ago -> leave it on so Windows signs in
    assert jobboot.boot_check(esp, reg, reboot=lambda: calls.append("x"), now=5150.0, armed_file=armed) == "armed-waiting"
    assert reg.values["AutoAdminLogon"] == "1" and calls == ["bootnext", "reboot"]
    # signed in: the agent turns it off again
    assert jobboot.disarm_if_armed(reg, armed) and reg.values["AutoAdminLogon"] == "0" and not armed.exists()
    assert not jobboot.disarm_if_armed(reg, armed)


def test_boot_check_leaves_normal_starts_alone_and_cleans_up(tmp_path):
    esp, armed = esp_dir(tmp_path), tmp_path / "armed.json"
    reg, calls = FakeRegistry(), []
    assert jobboot.boot_check(esp, reg, reboot=lambda: calls.append("reboot"), now=1e6, armed_file=armed) == "none"
    assert jobboot.boot_check(None, reg, reboot=lambda: calls.append("reboot"), now=1e6, armed_file=armed) == "none"
    jobboot.write_marker(esp, "old", now=1e6 - 2 * 86400)  # stale marker: ignored and removed
    assert jobboot.boot_check(esp, reg, reboot=lambda: calls.append("reboot"), now=1e6, armed_file=armed) == "none"
    assert jobboot.read_marker(esp) is None and calls == [] and reg.values["AutoAdminLogon"] == "0"
    # armed long ago but the sign-in never happened (wrong password...): turned off at the next start
    armed.write_text(json.dumps({"at": 1e6 - 3600}))
    reg.values["AutoAdminLogon"] = "1"
    assert jobboot.boot_check(esp, reg, reboot=lambda: None, now=1e6, armed_file=armed) == "disarmed-stale"
    assert reg.values["AutoAdminLogon"] == "0" and not armed.exists()


def test_boot_check_does_not_arm_without_credentials_or_bootnext(tmp_path):
    esp, armed = esp_dir(tmp_path), tmp_path / "armed.json"
    calls = []
    jobboot.write_marker(esp, "j", now=100.0)
    reg = FakeRegistry(user="")
    assert jobboot.boot_check(esp, reg, reboot=lambda: calls.append("reboot"), now=100.0, armed_file=armed) == "no-credentials"
    jobboot.write_marker(esp, "j", now=100.0)
    reg = FakeRegistry()
    r = jobboot.boot_check(esp, reg, reboot=lambda: calls.append("reboot"), now=100.0, armed_file=armed, next_boot_windows=lambda: False)
    assert r == "bootsequence-failed" and calls == [] and reg.values["AutoAdminLogon"] == "0" and not armed.exists()


def test_linux_switch_leaves_a_marker_and_never_loops(tmp_path, monkeypatch):
    esp = esp_dir(tmp_path)
    decisions = [{"action": "windows", "job_id": "gameupda-1"}]

    class FakeControllers:
        def __init__(self, *a, **k):
            pass

        def boot_decision(self, bt, force=False):
            return decisions[0]

    ran = []

    def fake_run(argv, **kw):
        ran.append(list(argv))
        return proc.ProcResult(argv=list(argv), code=0, stdout="", stderr="", timed_out=False, duration_s=0.0)

    monkeypatch.setattr(linux_switch, "Controllers", FakeControllers)
    monkeypatch.setattr(linux_switch, "boot_time", lambda: 0.0)
    monkeypatch.setattr(linux_switch, "set_next_boot", lambda method, target, run: "efibootmgr Boot0000")
    monkeypatch.setattr(linux_switch, "CANCEL_FILE", tmp_path / "cancel")
    cfg = Config({"controllers": [{"id": "nas", "url": "http://x"}], "secrets": {"api_token": "t" * 20},
                  "linux": {"esp_dir": str(esp), "state_dir": str(tmp_path / "state"), "grace_seconds": 0, "network_wait_seconds": 0}})
    assert linux_switch.run_boot_switch(cfg, run=fake_run, sleep=lambda s: None) == "rebooting"
    assert jobboot.read_marker(esp)["job"] == "gameupda-1" and ["systemctl", "reboot"] in ran
    # Windows' restart landed in Linux again for the same job: stop instead of looping
    assert linux_switch.run_boot_switch(cfg, run=fake_run, sleep=lambda s: None) == "loop-guard"
    # an ordinary boot removes a leftover marker
    decisions[0] = {"action": "none"}
    monkeypatch.setattr(linux_switch.time, "time", lambda: 1e9)
    assert linux_switch.run_boot_switch(cfg, run=fake_run, sleep=lambda s: None) == "none"
    assert jobboot.read_marker(esp) is None
