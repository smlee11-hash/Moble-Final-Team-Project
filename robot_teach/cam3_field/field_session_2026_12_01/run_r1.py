"""Launch R1 with the latest field-session configuration by default."""
from pathlib import Path
import sys

sys.path.insert(0,str(Path(__file__).resolve().parents[3]))
from robot_teach.cam3_field.r1_trial import main

if __name__=='__main__':
    raise SystemExit(main(['--field-session',*sys.argv[1:]]))
