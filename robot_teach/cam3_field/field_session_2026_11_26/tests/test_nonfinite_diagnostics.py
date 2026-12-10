"""Non-finite driver properties must not disable later pickup/EMPTY evidence."""
import json
import math
from types import SimpleNamespace

import cv2
import pytest

from test_r1_field_session import station,command,event
from test_station_clearance import observer,empties
from r4_session_trace import SessionTrace


@pytest.mark.parametrize('property_name',['focus','hardwareBrightness'])
@pytest.mark.parametrize('bad_value',[float('nan'),float('inf'),float('-inf')])
def test_nonfinite_camera_log_does_not_mutate_properties_or_stop_empty_logs(station,tmp_path,property_name,bad_value):
    session,arrival=station
    view,frame=observer();view.metadata=dict(focus=332,hardwareBrightness=10)
    def setting(prop):
        key='focus' if prop==cv2.CAP_PROP_FOCUS else 'hardwareBrightness'
        return bad_value if key==property_name else view.metadata[key]
    assert view.validate_camera(SimpleNamespace(get=setting))
    assert not view.camera_settings_match
    trace=SessionTrace(tmp_path/'camera.jsonl')
    session.diagnostics=trace;session.station_clearance=view
    try:
        session.trace('STATION_EMPTY_OPTION',source='startup',cameraSettings=view.camera_settings)
        assert not trace.disabled
        session.set_early_station_empty(True,.34)
        command(session,.5,dict(cmdId='nonfinite-ng',cmd='PICK_NG',arrivalId=arrival))
        event(session,1.,'AT_PICK_ABOVE')
        for stamp in (1.1,1.2,1.3):session.tick(frame,stamp,captured=stamp)
        assert len(empties(session))==1 and session.snapshot(1.3)['busy']
        assert not trace.disabled
        raw=view.camera_settings[property_name]
        assert (math.isnan(raw) if math.isnan(bad_value) else raw==bad_value)
    finally:trace.close()
    def reject_constant(token):raise AssertionError('Non-standard JSON: '+token)
    rows=[json.loads(line,parse_constant=reject_constant) for line in trace.path.read_text(encoding='utf-8').splitlines()]
    assert rows[0]['cameraSettings'][property_name] is None
    other='hardwareBrightness' if property_name=='focus' else 'focus'
    assert rows[0]['cameraSettings'][other]==view.metadata[other]
    assert any(r['event']=='PICKUP_LIFT_CONFIRMED' for r in rows)
    assert any(r['event']=='STATION_CLEARANCE_CHECK' and r['empty'] for r in rows)
    assert any(r['event']=='STATION_EMPTY_PUBLISH' and r['basis']=='early' for r in rows)
    assert rows[-1]['event']=='SESSION_CLOSED'


def test_nested_nonfinite_log_values_become_null_without_mutating_input(tmp_path):
    values=dict(focus=float('nan'),nested=[1,float('inf'),dict(value=float('-inf'))],pair=(2.,float('nan')))
    trace=SessionTrace(tmp_path/'nested.jsonl')
    try:
        assert trace.record('MEASUREMENT',values=values)
        assert trace.record('LATER_EVENT',valid=3.5)
        assert not trace.disabled
    finally:trace.close()
    rows=[json.loads(line) for line in trace.path.read_text(encoding='utf-8').splitlines()]
    assert rows[0]['values']==dict(focus=None,nested=[1,None,dict(value=None)],pair=[2.,None])
    assert rows[1]['valid']==3.5
    assert math.isnan(values['focus']) and math.isinf(values['nested'][1]) and isinstance(values['pair'],tuple)
