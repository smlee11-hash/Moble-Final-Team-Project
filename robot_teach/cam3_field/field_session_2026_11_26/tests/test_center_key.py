from pathlib import Path
import sys
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'runtime'))
from r4_center_key import CenterKey


def test_holding_c_does_not_retrigger_even_after_motion_finishes():
    down=[True]
    key=CenterKey(lambda:down[0])
    assert key.accept(ord('c'))
    for _ in range(150):
        assert not key.accept(255)  # Windows repeat delay / empty UI poll.
        assert not key.accept(ord('C'))
    down[0]=False
    for _ in range(20):assert not key.accept(ord('c'))  # buffered repeats
    assert not key.accept(255)  # Released and queue drained: rearm.
    down[0]=True
    assert key.accept(ord('c'))


def test_no_second_approval_state_is_created_by_repeat():
    key=CenterKey(lambda:True)
    accepted=[key.accept(code) for code in [ord('c'),255,255,ord('c'),ord('c')]]
    assert accepted==[True,False,False,False,False]
