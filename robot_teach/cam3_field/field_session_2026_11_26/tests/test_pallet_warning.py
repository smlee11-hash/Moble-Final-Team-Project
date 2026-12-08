from types import SimpleNamespace

from test_r1_field_session import station  # Also loads the field runtime import path.
from r4_pallet_warning import PalletWarnings


def records(visible):
    return {'B': SimpleNamespace(scene=SimpleNamespace(pallet_visible=visible))}


def feed(warning, start, stop, visible=False, enabled=True):
    for step in range(round((stop-start)*10)+1):
        stamp=round(start+step/10,3)
        warning.observe(records(visible),stamp,stamp,enabled)


def test_missing_pallet_warns_after_five_seconds_and_three_good_frames_clear():
    warning=PalletWarnings()
    feed(warning,0,4.9)
    assert not warning.text()
    warning.observe(records(False),5,5)
    assert 'pallet B' in warning.text()
    feed(warning,5.1,5.2,True)
    assert warning.text()
    warning.observe(records(True),5.3,5.3)
    assert not warning.text()


def test_deliberate_pick_occlusion_does_not_accumulate_missing_time():
    warning=PalletWarnings()
    feed(warning,0,4)
    feed(warning,4.1,20,enabled=False)
    feed(warning,20.1,24.9)
    assert not warning.text()
    warning.observe(records(False),25.1,25.1)
    assert warning.text()


def test_repeated_or_stale_images_cannot_make_a_pallet_warning():
    warning=PalletWarnings()
    warning.observe(records(False),0,0)
    for stamp in (1,3,10,30):
        warning.observe(records(False),stamp,0)
    assert not warning.text()


def test_pi_freshness_has_five_seconds_headroom_without_masking_fault(station):
    session,_=station
    session.status_pending=False
    session.last_status=10
    assert session.snapshot(14.99)['healthy']
    assert not session.snapshot(15.01)['healthy']
    session.fail('actual Pi fault')
    assert not session.snapshot(10)['healthy']
