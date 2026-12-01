"""Expose the December snapshot checks to the existing field-session CI suite."""
from pathlib import Path
import sys

SESSION=Path(__file__).resolve().parents[2]/'field_session_2026_12_01'
sys.path.insert(0,str(SESSION/'tests'))
from test_center_recovery import Recovery as TestCenterRecovery
from test_pickup_orientation import Planning as TestPickupOrientation
