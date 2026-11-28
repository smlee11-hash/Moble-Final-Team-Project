import json

import pytest

from robot_teach.cam3_field import r1_trial as trial


def arguments(*values):
    return trial.parser().parse_args(list(values))


def test_bundled_fixed_pair_and_camera_plane_match_without_devices(monkeypatch):
    monkeypatch.setattr(trial, "network_checks", lambda _args: pytest.fail("network opened"))
    assert trial.main([]) == 0


def test_wrong_profile_hash_is_rejected(tmp_path):
    args = arguments()
    checks = json.loads(args.checks.read_text())
    checks["profile"] = "mismatched"
    args.checks = tmp_path / "checks.json"
    args.checks.write_text(json.dumps(checks))
    with pytest.raises(ValueError, match="Profile/checks mismatch"):
        trial.file_checks(args)


def test_camera_number_change_requires_matching_saved_setup():
    with pytest.raises(ValueError, match="Saved camera setup differs"):
        trial.file_checks(arguments("--camera", "0"))


def test_changed_pallet_registration_is_rejected(tmp_path):
    args = arguments()
    data = json.loads(args.profile.read_text())
    data["palletCorrection"]["plane"]["referencePoints"][0][0] += 12
    args.profile = tmp_path / "profile.json"
    args.profile.write_text(json.dumps(data))
    # Relative profile checks bind the nominal route; the camera plane must
    # additionally match the saved image baseline.
    with pytest.raises(ValueError, match="Saved pallet reference differs"):
        trial.file_checks(args)


def test_network_probe_checks_files_without_constructing_robot(monkeypatch):
    captured = []
    class Socket:
        def __enter__(self):
            return self
        def __exit__(self, *_args):
            pass
    monkeypatch.setattr(trial.socket, "create_connection", lambda *a, **k: Socket())
    monkeypatch.setattr(trial.subprocess, "run", lambda cmd, **kw: captured.append(cmd))
    args = arguments("--mqtt-host", "broker.example", "--host", "r4-pi",
                     "--pi-folder", "./trial folder", "--serial-device", "/dev/serial-example")
    trial.network_checks(args)
    assert len(captured) == 1
    cmd = captured[0]
    assert "-T" in cmd and "BatchMode=yes" in cmd
    assert "test -r 16_box_to_pallet.py" in cmd[-1]
    assert "MyCobot" not in cmd[-1] and "send_angles" not in cmd[-1]
    assert "cd './trial folder'" in cmd[-1]


def test_live_command_uses_upper_r1_module_without_sequence():
    args = arguments("--mqtt-host", "broker.example", "--host", "r4-pi",
                     "--pi-folder", "./trial", "--serial-device", "/dev/serial-example")
    cmd = trial.live_command(args)
    assert "robot_teach.cam3_field.r4_auto_cycle_pallet" in cmd
    assert "--mqtt-host" in cmd and "--live" in cmd
    assert "--sequence" not in cmd and "--pallet-plane" not in cmd
    assert "runtime.r4_auto_cycle_pallet" not in cmd


def test_network_values_are_required_and_option_injection_rejected():
    with pytest.raises(ValueError, match="need --mqtt-host"):
        trial.network_checks(arguments())
    args = arguments("--mqtt-host", "broker.example", "--host=-Fbad",
                     "--pi-folder", "./trial", "--serial-device", "/dev/serial-example")
    with pytest.raises(ValueError, match="Invalid SSH host"):
        trial.network_checks(args)

def test_live_wrong_python_fails_before_any_device_access(monkeypatch):
    monkeypatch.setattr(trial.sys, "version_info", (3, 10, 0))
    monkeypatch.setattr(trial, "network_checks", lambda _args: pytest.fail("network opened"))
    monkeypatch.setattr(trial.subprocess, "call", lambda *a, **kw: pytest.fail("live started"))
    assert trial.main(["--live"]) == 1
