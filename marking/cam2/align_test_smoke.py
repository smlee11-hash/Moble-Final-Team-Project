import json
import time

from align_test import AlignmentWindow, POINTS


def run(app, folder):
    folder = folder.resolve()
    folder.mkdir(parents=True, exist_ok=True)
    window = AlignmentWindow(folder/'camera_settings.json')
    window.show()

    def wait_for(check):
        until = time.monotonic() + 12
        while time.monotonic() < until:
            app.processEvents()
            if check():
                return
            time.sleep(.02)
        raise RuntimeError(window.status.text())

    try:
        window.camera_button.click()
        wait_for(lambda: window.camera is not None and window.camera.binding()['width']>0)
        window.measure.click()
        wait_for(lambda: not window.busy)
        assert len(window.reference.pixels)==len(POINTS)
        assert all(window.table.item(i,1).text()!='—' for i in range(4))
        window.plotter_button.click()
        wait_for(lambda: not window.busy)
        window.move.click()
        wait_for(lambda: not window.busy)
        assert window.plotter.xy==[6.,100.01]
        x,y=POINTS['D1']
        d1_xy=[25.+x,83.+y]
        window.plotter.xy=d1_xy[:]
        window.camera.toggle_virtual_wafer()
        hidden_at=time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1]>hidden_at+.15)
        window.record.click()
        wait_for(lambda: not window.busy)
        assert window.pending_pair is not None and 0 not in window.work
        assert not window.export.isEnabled()
        window.move.click()
        wait_for(lambda: not window.busy)
        assert window.plotter.xy!=d1_xy
        window.verify_pending.click()
        wait_for(lambda: not window.busy)
        assert window.pending_pair is not None and 0 not in window.work
        window.camera.toggle_virtual_wafer()
        window.verify_pending.click()
        wait_for(lambda: not window.busy)
        assert window.pending_pair is None and window.work[0]==d1_xy,window.status.text()
        for i,(x,y) in list(enumerate(POINTS.values()))[1:]:
            window.plotter.xy=[25.+x,83.+y]
            window.table.selectRow(i)
            window.record.click()
            wait_for(lambda: not window.busy)
            assert i in window.work,window.status.text()
        assert '통과' in window.validation.text(),window.validation.text()
        assert window.plotter.commands==['$J=G91 G21 X1.000 Y0.000 F60.00']*2
        window.controls.setCurrentIndex(1)
        park=[10.,83.]
        window.plotter.xy=park[:]
        window.park_button.click()
        wait_for(lambda: not window.busy)
        assert window.park==park
        window.plotter.xy=[25.,83.]
        window.height_record['up'].click()
        wait_for(lambda: not window.busy)
        window.dz.setValue(-.4)
        window.z_move.click()
        wait_for(lambda: not window.busy)
        window.height_record['down'].click()
        wait_for(lambda: not window.busy)
        assert window.heights=={'up':0.,'down':-.4}
        window.table.selectRow(0)
        assert window.mark_button.isEnabled()
        window.mark_button.click()
        wait_for(lambda: not window.busy)
        assert '대기 위치 복귀 · CAM2 새 점 확인' in window.status.text(),window.status.text()
        assert window.plotter.xy==park and window.plotter.z==0.
        assert window.plotter.commands[-5:]==['G53 G1 Z0.000 F60',
                                              '$J=G91 G21 X-5.250 Y5.250 F60.00',
                                              'G53 G1 Z-0.400 F60','G53 G1 Z0.000 F60',
                                              '$J=G91 G21 X-9.750 Y-5.250 F60.00']
        window.camera.camera.clear_ink()
        cleaned_at=time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1]>cleaned_at+.15)
        window.auto_mark_button.click()
        wait_for(lambda: not window.busy)
        assert window.status.text()=='D1 마킹 · 펜 올림 확인 · 대기 위치 복귀 · CAM2 새 점 확인',window.status.text()
        assert all(abs(a-b)<.001 for a,b in zip(park,window.plotter.xy)) and window.plotter.z==0.
        assert window.plotter.commands[-3:-1]==['G53 G1 Z-0.400 F60','G53 G1 Z0.000 F60']
        window.write_csv(folder/'mapping.csv')
        assert len((folder/'mapping.csv').read_text(encoding='utf-8-sig').splitlines())==len(POINTS)+1
        window.grab().save(str(folder/'alignment.png'))
        result={'simulated':True,'die_centres':4,'jog_mm':[1,0],'recorded_pairs':len(window.work),
                'occluded_pair_verified_after_jog':True,
                'recorded_g54_z':window.heights,'selected_point_mark':True,
                'automatic_detect_mark_raise_park_and_verify':True,'park_g54':park,
                'validation':window.validation.text(),'motion_commands':window.plotter.commands}
        expected_work = window.work.copy()
        window.save_profile_button.click()
        wait_for(lambda: not window.busy)
        assert '설정을 저장했습니다' in window.status.text()
        window.close()
        window = AlignmentWindow(folder/'camera_settings.json')
        window.show()
        assert not window.work and not window.load_profile_button.isEnabled()
        window.camera_button.click()
        wait_for(lambda: window.camera is not None and window.camera.binding()['width'] > 0)
        window.plotter_button.click()
        wait_for(lambda: window.plotter is not None and not window.busy)
        window.plotter.wco = [0., 0., .4]
        window.load_profile_button.click()
        wait_for(lambda: not window.busy)
        assert not window.work and '오프셋' in window.status.text(), window.status.text()
        assert not window.plotter.commands
        window.plotter.wco = [0., 0., 0.]
        window.load_profile_button.click()
        wait_for(lambda: not window.busy)
        assert window.work == expected_work, window.status.text()
        assert window.heights == {'up': 0., 'down': -.4} and window.park == park
        assert '불러오기 완료' in window.status.text()
        assert not window.r1.armed and not window.plotter.commands
        assert window.auto_mark_button.isEnabled()
        result['profile_survives_window_restart'] = True
        result['changed_wco_rejected_without_motion'] = True
        (folder/'self_test.json').write_text(json.dumps(result,indent=2,ensure_ascii=False),encoding='utf-8')
    finally:
        window.close()
        app.processEvents()
    return 0
