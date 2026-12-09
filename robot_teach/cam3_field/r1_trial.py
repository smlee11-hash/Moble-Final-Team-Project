"""H-006 R4 file checks and one-wafer R1 launcher. Default: no device access."""
import argparse
import importlib
import json
from pathlib import Path
import re
import shlex
import socket
import subprocess
import sys

from .r4_auto_cycle_pallet import (
    CamVision, Field, RelativePalletMapping, load_camera_references,
)

ROOT = Path(__file__).resolve().parents[2]
RUNTIME = Path(__file__).with_name("field_session_2026_11_26") / "runtime"
LATEST_CONFIG = RUNTIME / "r4_pallets_ab_120112.json"


def parser():
    result = argparse.ArgumentParser(description=__doc__)
    result.add_argument("--live", action="store_true",
                        help="open the existing R1 camera program; G still requires the operator")
    result.add_argument("--network", action="store_true",
                        help="also check TCP and SSH helper availability, without robot commands")
    result.add_argument("--field-session", action="store_true",
                        help="use the final CAM3 A/B/NG runtime with R1")
    result.add_argument("--early-station-empty", action="store_true",
                        help="opt in to pre-CENTER empty reports; default OFF, O toggles at idle CENTER")
    result.add_argument("--field-config", type=Path,
                        help="local copy of the final A/B setup with matching camera references")
    result.add_argument("--profile", type=Path, default=RUNTIME / "r4_feed_profile_fixed_pick.json")
    result.add_argument("--checks", type=Path, default=RUNTIME / "r4_feed_clear_checks_fixed_pick.json")
    result.add_argument("--references", type=Path, default=RUNTIME / "r4_camera_references.npz")
    result.add_argument("--sticker-config", type=Path,
                        default=ROOT / "inspection/config/inspection.example.yaml")
    result.add_argument("--camera", type=int,
                        help="defaults to the camera index stored in the selected references")
    result.add_argument('--station-clearance', type=Path,
                        help='PC-local empty-tray reference matching this USB camera index')
    result.add_argument("--backend", choices=("DSHOW", "MSMF", "ANY"), default="DSHOW")
    result.add_argument("--brightness", type=int, default=85)
    result.add_argument("--mqtt-host")
    result.add_argument("--mqtt-port", type=int, default=1883)
    result.add_argument("--host", help="local SSH alias or user@host")
    result.add_argument("--pi-folder")
    result.add_argument("--serial-device")
    result.add_argument("--stream-port", type=int,
                        help="--field-session only: WPF operator-screen CAM3 MJPEG port (default off; number chosen on site)")
    return result


def saved_camera(args, references):
    if args.camera is None:
        import numpy as np
        with np.load(references, allow_pickle=False) as archive:
            args.camera = int(json.loads(str(archive['metadata'].item()))['camera'])


def file_checks(args):
    """Load saved arrays, never VideoCapture, MQTT, or a robot connection."""
    import cv2
    from robot_teach.cam3_view.pallet_tracking import PalletPlane, reference_centers

    for name in ("profile", "checks", "references", "sticker_config"):
        if not getattr(args, name).is_file():
            raise ValueError("Missing file: " + name)
    saved_camera(args, args.references)
    if args.camera < 0 or not 25 <= args.brightness <= 400:
        raise ValueError("Invalid camera index or brightness.")
    field = Field(json.loads(args.profile.read_text(encoding="utf-8-sig")))
    checks = json.loads(args.checks.read_text(encoding="utf-8-sig"))
    if not field.certified(checks):
        raise ValueError("Profile/checks mismatch. Use a matching verified pair; do not regenerate its hash.")
    vision = CamVision(cv2, fixed_pick=field.fixed_pick)
    load_camera_references(args.references, vision, field.frame, args.camera, args.backend)
    if set(vision.regions) != {"PICK", "A"} or "PICK" not in vision.references:
        raise ValueError("Saved pickup ROI/empty reference or pallet ROI is missing.")
    pallet = vision.bench.pallets.get("A")
    if (pallet is None or len(pallet.slots) != 4 or pallet.anchors is None
            or len(pallet.anchors.patches) != 4
            or any(slot.occupied is None for slot in pallet.slots)):
        raise ValueError("Four pallet corners and empty/occupied pocket references are required.")
    if field.pallet_correction is not None:
        data = field.pallet_correction["plane"]
        plane = (RelativePalletMapping(data)
                 if field.pallet_correction.get("mode") == "relative-taught"
                 else PalletPlane(data))
        if plane.frame != field.frame:
            raise ValueError("Pallet plane and profile frame differ.")
        centers = reference_centers(pallet)
        # This also rejects a camera baseline from a different pallet registration.
        plane.offsets(centers, centers, field.frame)
    return field, vision.brightness


def field_session_checks(args):
    """Load the same A/B/NG files the live window will use, without opening devices."""
    if any(getattr(args, name) != RUNTIME / filename for name, filename in (
        ("profile", "r4_feed_profile_fixed_pick.json"),
        ("checks", "r4_feed_clear_checks_fixed_pick.json"),
        ("references", "r4_camera_references.npz"),
    )):
        raise ValueError("Use --field-config for the final A/B setup.")
    if not args.sticker_config.is_file():
        raise ValueError("Missing sticker configuration.")
    args.config = args.field_config or LATEST_CONFIG
    config = json.loads(args.config.read_text(encoding="utf-8-sig"))
    saved_camera(args, args.config.parent / config['pallets']['A']['references'])
    args.pallets, args.sequence, args.resume_pallet = "AB", False, None
    sys.path.insert(0, str(RUNTIME))
    from r4_pallets_ab import camera_window, load_alignment_marks, load_records, read_json
    from r4_ng_conveyor import validate_route
    from r4_slot_recovery import PocketEmptyCheck

    folder, frame_size, records = load_records(args)
    if args.station_clearance is not None:
        from r4_station_clearance import StationClearance
        StationClearance.load(args.station_clearance,records['A'].vision,frame_size,args.camera,args.backend)
        print('R1_STATION_CLEARANCE_REFERENCE:',args.station_clearance.resolve())
    print('R1_CONFIG:', args.config.resolve())
    for name,record in records.items():
        print('R1_TEACHING:', name, record.profile_path.resolve())
        print('R1_CAMERA_REFERENCE:', name, record.references_path.resolve())
    load_alignment_marks(folder, frame_size)
    for name, record in records.items():
        if record.readiness() != "READY":
            raise ValueError(f"{name}: {record.readiness()}")
        if (not record.field.fixed_pick or not record.field.direct_transfer or record.mapping is None
                or record.camera_axes is None
                or record.alignment_config.get("targetDirection") != "screen-up"):
            raise ValueError(f"{name}: fixed pickup, direct transfer, pallet mapping and screen-up notch setup are required.")
        pallet = record.vision.bench.pallets["A"]
        centers = record.vision.pallet_tracking.reference_centers(pallet)
        record.mapping.offsets(centers, centers, frame_size)
    a, b = (records[name].field for name in ("A", "B"))
    shared = ("center", "above", "pick_joints", "jaw_references", "gripper_speed")
    if any(getattr(a, key) != getattr(b, key) for key in shared):
        raise ValueError("The A/B profiles must share CENTER, PICK and gripper settings.")
    validate_route(a.data, read_json(folder / "r4_ng_conveyor_teaching.json", {}))
    recovery = PocketEmptyCheck(folder, frame_size, records)
    missing = sorted(set(records) - set(recovery.references))
    if missing:
        print("RECOVERY_FULL_POCKET_REFERENCE_MISSING:", ", ".join(missing))
    return camera_window, a, records["A"].vision.brightness


def network_checks(args):
    if not all((args.mqtt_host, args.host, args.pi_folder, args.serial_device)):
        raise ValueError("Network/live checks need --mqtt-host, --host, --pi-folder and --serial-device.")
    if not 1 <= args.mqtt_port <= 65535:
        raise ValueError("Invalid MQTT port.")
    if not re.fullmatch(r"[A-Za-z0-9_.@:-]+", args.host) or args.host.startswith("-"):
        raise ValueError("Invalid SSH host.")
    with socket.create_connection((args.mqtt_host, args.mqtt_port), timeout=5):
        pass
    print("BROKER_TCP_OK (MQTT message exchange still needs R1).", flush=True)
    # No serial port is opened and no MyCobot object is constructed.
    probe = (
        "import importlib.util,sys; "
        "assert sys.version_info >= (3,8); "
        "assert importlib.util.find_spec('pymycobot') is not None; "
        "print('PI_HELPERS_OK',sys.version.split()[0])"
    )
    remote = (
        "cd " + shlex.quote(args.pi_folder)
        + " && test -r 16_box_to_pallet.py && test -r 13_mock_wafer_pick.py"
        + " && test -e " + shlex.quote(args.serial_device)
        + " && python3 -B -c " + shlex.quote(probe)
    )
    subprocess.run(
        ["ssh", "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=5", args.host, remote],
        check=True, timeout=15,
    )


def live_command(args):
    command = [
        sys.executable, "-B", "-m", "robot_teach.cam3_field.r4_auto_cycle_pallet", "--live",
        "--host", args.host, "--pi-folder", args.pi_folder, "--serial-device", args.serial_device,
        "--profile", str(args.profile.resolve()), "--checks", str(args.checks.resolve()),
        "--references", str(args.references.resolve()),
        "--sticker-config", str(args.sticker_config.resolve()),
        "--camera", str(args.camera), "--backend", args.backend,
        "--brightness", str(args.brightness),
        "--mqtt-host", args.mqtt_host, "--mqtt-port", str(args.mqtt_port),
    ]
    # Live correction comes from the selected profile's palletCorrection.plane.
    # The legacy external --pallet-plane is only used by the preview.
    return command


def main(argv=None):
    args = parser().parse_args(argv)
    try:
        if args.early_station_empty and not args.field_session:
            raise ValueError("--early-station-empty requires --field-session.")
        if args.field_config and not args.field_session:
            raise ValueError("--field-config requires --field-session.")
        if args.station_clearance and not args.field_session:
            raise ValueError('--station-clearance requires --field-session.')
        if args.field_session:
            window, field, saved_brightness = field_session_checks(args)
            print("FILE_CHECK_OK: final A/B profiles, camera references and NG teaching.")
        else:
            field, saved_brightness = file_checks(args)
            print("FILE_CHECK_OK: matching profile/checks, camera references and pallet mapping.")
        print(f"SDK speeds: travel={field.travel_speed}, pickup={field.pickup_speed}, "
              f"pallet={field.near_speed}, gripper={field.gripper_speed}")
        print(f"Saved camera brightness={saved_brightness}; this saved value is restored at launch.")
        if args.live:
            if sys.version_info[:2] != (3, 11):
                raise ValueError("Use the field Python 3.11 environment for the live trial.")
            for dependency in ("paho.mqtt.client", "yaml"):
                importlib.import_module(dependency)
        if args.network or args.live:
            network_checks(args)
        if args.live:
            if args.field_session:
                print("R1 A/B/NG: verify CENTER and the empty gripper, then press G.", flush=True)
                window(args)
                return 0
            print("R1 A1 trial: verify actual setup, CENTER, empty gripper and A1; "
                  "G arms the R1 command receiver. No standalone N/sequence.", flush=True)
            return subprocess.call(live_command(args), cwd=ROOT)
        print("No camera, MQTT client or robot motion started. "
              "Site alignment, gripper empty and live R1 messages remain unverified.")
        return 0
    except (OSError, ValueError, KeyError, TypeError, ImportError, RuntimeError, subprocess.SubprocessError) as exc:
        print("PRECHECK_FAILED:", str(exc), file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
