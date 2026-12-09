import json

import numpy as np
import pytest

from robot_teach.cam3_field.r4_camera_index import derive_reference


def test_real_derived_camera_setup_keeps_complete_routes_and_state_identity(tmp_path):
    from test_r1_field_session import r1_trial
    from r4_slot_recovery import RecoveryStore
    from r4_station_clearance import StationClearance
    from robot_teach.cam3_field.r4_camera_index import main
    config=r1_trial.LATEST_CONFIG
    clearance=r1_trial.RUNTIME/'r4_station_clearance.npz'
    output=tmp_path/'pc'
    main(['--config',str(config),'--station-clearance',str(clearance),'--camera','1',
          '--output',str(output),'--same-camera-confirmed'])
    args=r1_trial.parser().parse_args(['--field-session','--field-config',str(output/'pallets_pc.json'),
                                      '--station-clearance',str(output/'station_clearance.npz'),'--camera','1'])
    r1_trial.field_session_checks(args)
    from r4_pallets_ab import load_records
    _,frame,records=load_records(args)
    StationClearance.load(args.station_clearance,records['A'].vision,frame,1,args.backend)
    assert RecoveryStore.for_line(config,'example.invalid',1883).path==RecoveryStore.for_line(args.field_config,'example.invalid',1883).path


def test_camera_index_copy_preserves_images_roi_and_optical_settings(tmp_path):
    metadata=dict(camera=0,roi=[10,20,30,40],frame=[1920,1080],focus=332,hardwareBrightness=10)
    image=np.arange(1200,dtype=np.uint8).reshape(30,40)
    source=tmp_path/'old.npz';target=tmp_path/'pc.npz'
    np.savez(source,metadata=np.array(json.dumps(metadata)),emptyGray=image)
    before=source.read_bytes()
    derive_reference(source,target,1)
    assert source.read_bytes()==before
    with np.load(target,allow_pickle=False) as archive:
        new=json.loads(str(archive['metadata'].item()))
        assert new==dict(metadata,camera=1)
        np.testing.assert_array_equal(archive['emptyGray'],image)
    with pytest.raises(ValueError):derive_reference(source,source,1)
    with pytest.raises(ValueError):derive_reference(source,target,1)
