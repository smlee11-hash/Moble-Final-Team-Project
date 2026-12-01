"""Stage pallet placement and approach poses without changing the production profile."""
import argparse
from datetime import datetime, timezone
import fcntl
import json
from pathlib import Path
import runpy
import signal
import statistics
import tempfile
import time

from pymycobot import MyCobot280


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pose", choices=tuple("A%s_%s" % (i, kind) for i in range(1,5) for kind in ("PLACE", "ABOVE")))
    parser.add_argument("--file", help="staging JSON from the first teaching")
    parser.add_argument("--open-gripper", action="store_true", help="open gripper after operator has supported the wafer")
    parser.add_argument('--serial-device',required=True)
    args = parser.parse_args()
    trial = runpy.run_path("16_box_to_pallet.py")
    helper = trial["load_helper"]()
    if args.file:
        helper.FILE = Path(args.file)
        if not helper.FILE.is_file():
            raise ValueError("Staging teaching file does not exist.")
    else:
        with tempfile.NamedTemporaryFile(mode="w", prefix="r4_pallet_reteaching_",
                                         suffix=".json", dir=".", delete=False) as output:
            output.write('{"mode":"pallet_reteaching","poses":{}}\n')
            helper.FILE = Path(output.name)
    for name in ("SIGINT", "SIGTERM", "SIGHUP"):
        signal.signal(getattr(signal, name), helper.interrupt)
    bench = None
    with Path(".cam3_pallet_a_cycle.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        try:
            bench = helper.Bench(MyCobot280(args.serial_device, 1000000))
            trial["require_idle"](bench, allow_paused=True)
            print("STAGING FILE:", helper.FILE, flush=True)
            print("Empty open gripper; belts stopped. Stage:", args.pose, flush=True)
            if args.open_gripper:
                print("OPENING GRIPPER: keep the wafer supported.", flush=True)
                if not bench.gripper(False):
                    raise RuntimeError("Gripper opening unconfirmed.")
            bench.teach(args.pose)
            data = json.loads(helper.FILE.read_text())
            if args.pose not in data["poses"]:
                print("No replacement pose saved.", flush=True)
                return
            trial["require_idle"](bench, allow_paused=True)
            if bench.robot.is_all_servo_enable() != 1:
                raise RuntimeError("Servo hold unconfirmed.")
            samples = []
            for _ in range(3):
                bench.error_check()
                coords = bench.robot.get_coords()
                if not helper.valid(coords):
                    raise RuntimeError("Cartesian feedback unavailable.")
                samples.append(coords)
                time.sleep(.25)
            if max(max(row[i] for row in samples)-min(row[i] for row in samples)
                   for i in range(6)) > 1:
                raise RuntimeError("Cartesian feedback unstable.")
            if helper.delta(bench.angles(), data["poses"][args.pose]) > .5:
                raise RuntimeError("Pose moved during measurement.")
            data.setdefault("measuredCoords", {})[args.pose] = [
                statistics.median(row[i] for row in samples) for i in range(6)]
            data["updatedUtc"] = datetime.now(timezone.utc).isoformat()
            temporary = helper.FILE.with_suffix(".tmp")
            temporary.write_text(json.dumps(data, indent=2)+"\n")
            temporary.replace(helper.FILE)
            print("MEASURED:", data["measuredCoords"][args.pose], flush=True)
            print("STAGING FILE:", helper.FILE, flush=True)
        finally:
            if bench is not None:
                bench.stop()


if __name__ == "__main__":
    main()
