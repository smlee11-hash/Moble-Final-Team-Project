import json
import time
from unittest.mock import patch

import numpy as np
from PySide6.QtWidgets import QMessageBox

from align_test import AlignmentWindow, CHECK_ROW, OUTER_ROWS, POINTS, Reference
from aligned_mark import CIRCLE_DIAMETER_MM
from alignment_profile import AlignmentProfile
from engine import BenchPlotter
from r5.geometry import transform
from r5.plotter import MotionError


def run(app, folder, *, mark_x_offset_mm=0.):
    folder = folder.resolve()
    folder.mkdir(parents=True, exist_ok=True)
    window = AlignmentWindow(folder/'camera_settings.json', mark_x_offset_mm=mark_x_offset_mm)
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
        window.mode.setCurrentIndex(1)
        assert not window.port.isReadOnly()
        window.port.setText('invalid')
        with patch('align_test.G54Plotter') as connect:
            window.plotter_button.click()
            assert not window.busy and 'COM 번호' in window.status.text()
            connect.assert_not_called()
        window.port.setText(' com42 ')
        with patch('align_test.G54Plotter', return_value=BenchPlotter()) as connect:
            window.plotter_button.click()
            wait_for(lambda: window.plotter is not None and not window.busy)
            connect.assert_called_once_with('COM42', 115200)
        assert window.port.isReadOnly()
        assert window.plotter_port_path.read_text(encoding='utf-8').strip() == 'COM42'
        window.close()
        window = AlignmentWindow(folder/'camera_settings.json', mark_x_offset_mm=mark_x_offset_mm)
        window.show()
        assert window.port.text() == 'COM42' and window.port.isReadOnly()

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
        assert '대기 위치 복귀 · CAM2 원형 자국 확인' in window.status.text(),window.status.text()
        assert window.plotter.xy==park and window.plotter.z==0.
        assert window.port.isReadOnly()
        assert sum(cmd.startswith('G53 G1 X') for cmd in window.plotter.commands) == 24
        assert window.plotter.commands[-2] == 'G53 G1 Z0.000 F100'
        window.camera.camera.clear_ink()
        cleaned_at=time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1]>cleaned_at+.15)
        window.auto_mark_button.click()
        wait_for(lambda: not window.busy)
        assert window.status.text()=='D1 마킹 · 펜 올림 확인 · 대기 위치 복귀 · CAM2 원형 자국 확인',window.status.text()
        assert all(abs(a-b)<.001 for a,b in zip(park,window.plotter.xy)) and window.plotter.z==0.
        assert sum(cmd.startswith('G53 G1 X') for cmd in window.plotter.commands) == 48
        assert window.plotter.commands[-2] == 'G53 G1 Z0.000 F100'
        window.write_csv(folder/'mapping.csv')
        assert len((folder/'mapping.csv').read_text(encoding='utf-8-sig').splitlines())==len(POINTS)+1
        window.grab().save(str(folder/'alignment.png'))
        result={'simulated':True,'die_centres':4,'jog_mm':[1,0],'recorded_pairs':len(window.work),
                'plotter_port_checked_and_restored':True,
                'occluded_pair_verified_after_jog':True,
                'recorded_g54_z':window.heights,'selected_point_mark':True,
                'automatic_detect_mark_raise_park_and_verify':True,'park_g54':park,
                'validation':window.validation.text(),'motion_commands':window.plotter.commands}
        expected_work = window.work.copy()
        window.feed.setValue(600)
        window.save_profile_button.click()
        wait_for(lambda: not window.busy)
        assert '설정을 저장했습니다' in window.status.text()
        window.close()
        window = AlignmentWindow(folder/'camera_settings.json', mark_x_offset_mm=mark_x_offset_mm)
        window.show()
        assert not window.work and not window.load_profile_button.isEnabled()
        window.camera_button.click()
        wait_for(lambda: window.camera is not None and window.camera.binding()['width'] > 0)
        window.plotter_button.click()
        wait_for(lambda: window.plotter is not None and not window.busy)
        window.standalone_virtual_wafer.click()
        hidden_at = time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1] > hidden_at + .15)
        window.plotter.wco = [0., 0., .4]
        window.standalone_clear.setChecked(True)
        window.load_profile_button.click()
        wait_for(lambda: not window.busy)
        assert not window.work and '오프셋' in window.status.text(), window.status.text()
        assert not window.standalone_clear.isChecked()
        assert not window.plotter.commands
        window.plotter.wco = [0., 0., 0.]
        window.standalone_clear.setChecked(True)
        window.load_profile_button.click()
        wait_for(lambda: not window.busy)
        assert window.work == expected_work, window.status.text()
        assert window.feed.value() == 600
        assert window.heights == {'up': 0., 'down': -.4} and window.park == park
        assert '불러오기 완료' in window.status.text()
        assert not window.standalone_clear.isChecked()
        assert not window.r1.armed and not window.plotter.commands
        assert window.auto_mark_button.isEnabled()
        result['profile_survives_window_restart'] = True
        result['profile_loads_without_wafer'] = True
        result['changed_wco_rejected_without_motion'] = True

        window.plotter.xy = park[:]
        window.standalone_virtual_wafer.click()
        shown_at = time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1] > shown_at + .15)
        window.standalone_button.click()
        wait_for(lambda: not window.busy)
        assert '빈 작업대에서 다시 시작' in window.status.text()
        assert not window.plotter.commands and window.r1.client is None
        window.standalone_virtual_wafer.click()
        hidden_at = time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1] > hidden_at + .15)
        window.standalone_button.click()
        wait_for(lambda: window.status.text().startswith('빈 작업대 확인'))
        assert window.busy and not window.mark_button.isEnabled() and not window.mqtt_button.isEnabled()
        assert window.standalone_button.isEnabled() and window.stop_button.isEnabled()
        assert not window.plotter.commands

        window.standalone_virtual_wafer.click()
        wait_for(lambda: 'D1 끊김 마킹 확인' in window.status.text())
        assert window.plotter.commands.count('G53 G1 Z-0.400 F100') == 1
        assert all(command.endswith(' F600.00') for command in window.plotter.commands
                   if command.startswith('$J='))
        assert window.plotter.xy == park and window.plotter.z == 0.
        kept_until = time.monotonic() + 1.
        wait_for(lambda: time.monotonic() >= kept_until)
        assert '원판을 제거하세요' in window.status.text()
        assert window.plotter.commands.count('G53 G1 Z-0.400 F100') == 1
        window.standalone_virtual_wafer.click()
        wait_for(lambda: window.status.text().startswith('빈 작업대 확인'))
        window.standalone_virtual_wafer.click()
        wait_for(lambda: 'D1 끊김 마킹 확인' in window.status.text())
        assert window.plotter.commands.count('G53 G1 Z-0.400 F100') == 2
        assert window.plotter.xy == park and window.plotter.z == 0.
        assert window.r1.client is None
        window.standalone_button.click()
        wait_for(lambda: not window.busy)
        assert window.standalone is None and not window.plotter.cancel.is_set()
        result['standalone_two_wafers_without_mqtt'] = True
        result['standalone_requires_empty_and_does_not_repeat'] = True

        window.camera.camera.clear_ink()
        cleaned_at = time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1] > cleaned_at + .15)
        motion_before = window.plotter.commands[:]
        window.feed.setValue(300)
        window.compute_map_button.click()
        wait_for(lambda: not window.busy)
        assert window.mark_map_button.isEnabled(), window.status.text()
        assert window.planned_rings
        with patch('align_test.circle_targets', side_effect=MotionError('원 둘레가 보정 영역 밖입니다.')):
            window.compute_map_button.click()
            assert not window.planned_rings
            wait_for(lambda: not window.busy)
        assert '원 둘레가 보정 영역 밖' in window.status.text()
        assert not window.planned_rings and not window.mark_map_button.isEnabled()
        window.compute_map_button.click()
        wait_for(lambda: not window.busy)
        assert window.mark_map_button.isEnabled(), window.status.text()
        assert window.plotter.commands == motion_before and window.r1.client is None
        assert window.wafer_map_table.item(0, 1).text() == '끊김'
        assert window.wafer_map_table.item(1, 1).text() == '정상'
        assert window.wafer_map_table.item(1, 3).text() == '—'
        prepared = window.prepared_map[1]
        centre = [float(x) for x in window.wafer_map_table.item(0, 2).text().split(',')]
        assert all(abs(a-b) < .15 for a,b in zip(centre, d1_xy)), centre
        planned = [float(x) for x in window.wafer_map_table.item(0, 3).text().split(',')]
        assert all(abs(a-b) < .001 for a,b in zip(planned, prepared.targets[0]['work_mm']))
        [(die, pixel, rim)] = window.planned_rings
        assert die == 'D1' and 'circle_work_mm' not in prepared.targets[0]
        matrix = window.prepared_map[0].calibration.matrix
        np.testing.assert_allclose(transform(matrix, [pixel])[0], prepared.targets[0]['work_mm'])
        shown_work_rim = transform(matrix, rim)
        np.testing.assert_allclose(
            np.linalg.norm(shown_work_rim - prepared.targets[0]['work_mm'], axis=1),
            CIRCLE_DIAMETER_MM / 2,
        )
        window.table.selectRow(0)
        for zoom in (1, 2, 4):
            window.zoom.setCurrentIndex(window.zoom.findData(zoom))
            window.preview()
            preview = window.video.pixmap().toImage()
            height, width = window.camera.snapshot(False)[0].shape[:2]
            crop_w, crop_h = width // zoom, height // zoom
            cx, cy = window.reference.pixels[0]
            x0 = min(max(0, round(cx - crop_w / 2)), width - crop_w)
            y0 = min(max(0, round(cy - crop_h / 2)), height - crop_h)
            scale = min(window.video.width() / crop_w, window.video.height() / crop_h)
            color = preview.pixelColor(round((pixel[0] - x0) * scale), round((pixel[1] - y0) * scale))
            assert color.green() > max(color.red(), color.blue()) + 40, (zoom, color.name())
        window.zoom.setCurrentIndex(window.zoom.findData(1))
        window.feed.setValue(600)
        window.mark_map_button.click()
        assert not window.planned_rings
        wait_for(lambda: not window.busy)
        assert 'D1 마킹 확인' in window.status.text(), window.status.text()
        new_motion = window.plotter.commands[len(motion_before):]
        centre_x, centre_y = prepared.targets[0]['work_mm']
        x = centre_x + CIRCLE_DIAMETER_MM / 2 + mark_x_offset_mm - park[0]
        y = centre_y - park[1]
        assert new_motion[0] == f'$J=G91 G21 X{x:.3f} Y{y:.3f} F600.00', new_motion
        assert new_motion[-1] == f'$J=G91 G21 X{-x:.3f} Y{-y:.3f} F600.00', new_motion
        assert new_motion.count('G53 G1 Z-0.400 F100') == 1
        assert window.plotter.xy == park and window.plotter.z == 0.
        assert not window.mark_map_button.isEnabled() and window.prepared_map is None
        np.testing.assert_allclose(shown_work_rim, prepared.targets[0]['circle_work_mm'])
        result['planned_ring_matches_marking_and_clears'] = True

        add_circle = window.camera.add_circle

        def add_offset_circle(path):
            add_circle([[x + 3., y] for x, y in path])

        for draw in (lambda _: None, add_offset_circle):
            window.camera.camera.clear_ink()
            cleaned_at = time.monotonic()
            wait_for(lambda: window.camera.snapshot(False)[1] > cleaned_at + .15)
            window.compute_map_button.click()
            wait_for(lambda: not window.busy)
            assert window.mark_map_button.isEnabled(), window.status.text()
            with patch.object(window.camera, 'add_circle', side_effect=draw):
                window.mark_map_button.click()
                wait_for(lambda: not window.busy)
            assert window.status.text().startswith('NG · 마킹 검증 실패'), window.status.text()
            assert window.plotter.xy == park and window.plotter.z == 0.
        result['wafer_map_missing_or_offset_dot_reports_ng'] = True

        window.camera.camera.clear_ink()
        cleaned_at = time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1] > cleaned_at + .15)
        window.compute_map_button.click()
        wait_for(lambda: not window.busy)
        assert window.mark_map_button.isEnabled()
        window.camera.toggle_virtual_wafer()
        hidden_at = time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1] > hidden_at + .15)
        motion_before = window.plotter.commands[:]
        window.mark_map_button.click()
        wait_for(lambda: not window.busy)
        assert window.plotter.commands == motion_before and not window.mark_map_button.isEnabled()
        assert '정지 상태를 안정적으로 확인하지 못했습니다' in window.status.text()
        result['wafer_map_displays_g54_without_motion_until_clicked'] = True
        result['wafer_map_marks_displayed_coordinates_once'] = True
        result['wafer_map_rejects_removed_wafer'] = True

        for button, device in ((window.camera_button, 'camera'), (window.plotter_button, 'plotter')):
            window.standalone_clear.setChecked(True)
            with patch.object(QMessageBox, 'question', return_value=QMessageBox.StandardButton.Yes):
                button.click()
                wait_for(lambda: not window.busy)
            assert getattr(window, device) is None and not window.standalone_clear.isChecked()
            window.standalone_clear.setChecked(True)
            button.click()
            wait_for(lambda: not window.busy)
            assert getattr(window, device) is not None and not window.standalone_clear.isChecked()
        result['standalone_safety_cleared_on_reconnect_and_profile_load'] = True

        wait_for(lambda: window.camera.binding()['width'] > 0)
        window.belt_extension.setChecked(True)
        window.belt_top.setValue(120)
        window.belt_bottom.setValue(680)
        window.belt_left_padding.setValue(40)
        window.belt_right_padding.setValue(25)
        window.measure.click()
        wait_for(lambda: not window.busy)
        expanded = window.reference
        assert expanded is not None and expanded.belt_rows == (120, 680), window.status.text()
        assert expanded.belt_x_padding == (40, 25)
        original = Reference.from_pose(expanded.pose, expanded.binding)
        y_only = Reference.from_pose(expanded.pose, expanded.binding, expanded.belt_rows)
        assert expanded.pixels[:OUTER_ROWS.start] == original.pixels[:OUTER_ROWS.start]
        corners = np.asarray(expanded.pixels)[OUTER_ROWS]
        np.testing.assert_array_equal(corners[:, 1], [120., 120., 680., 680.])
        old_corners = np.asarray(original.pixels)[OUTER_ROWS]
        y_only_corners = np.asarray(y_only.pixels)[OUTER_ROWS]
        for a, b in ((0, 3), (1, 2)):
            dx, dy = old_corners[b] - old_corners[a]
            np.testing.assert_allclose((y_only_corners[[a, b], 0] - old_corners[a, 0]) * dy,
                                       (corners[[a, b], 1] - old_corners[a, 1]) * dx)
        np.testing.assert_allclose(corners[:, 0] - y_only_corners[:, 0], [-40., 25., 25., -40.])
        with np.testing.assert_raises_regex(ValueError, '화면을 벗어납니다'):
            Reference.from_pose(expanded.pose, expanded.binding, expanded.belt_rows,
                                (expanded.binding['width'], 0))

        window.origin = window.height_origin = window.park_origin = (window.plotter.epoch, [0., 0., 0.])
        window.heights = {'up': 0., 'down': -.4}
        window.park = window.plotter.xy[:]
        window.work = {i: [x / 20., y / 20.] for i, (x, y) in enumerate(expanded.pixels[:OUTER_ROWS.start])}
        window.refresh()
        assert not window.save_profile_button.isEnabled()
        window.work.update({i: [expanded.pixels[i][0] / 20., expanded.pixels[i][1] / 20.] for i in OUTER_ROWS})
        window.refresh()
        out_of_old_area = transform(expanded.pose, [(0., 13.)])
        np.testing.assert_allclose(window.build_calibration().project(out_of_old_area), out_of_old_area / 20.,
                                   atol=.001)
        window.save_profile_button.click()
        wait_for(lambda: not window.busy)
        assert '설정을 저장했습니다' in window.status.text(), window.status.text()
        window.camera.toggle_virtual_wafer()
        hidden_at = time.monotonic()
        wait_for(lambda: window.camera.snapshot(False)[1] > hidden_at + .15)
        window.belt_top.setValue(365)
        window.belt_bottom.setValue(750)
        window.belt_left_padding.setValue(0)
        window.belt_right_padding.setValue(0)
        window.load_profile_button.click()
        wait_for(lambda: not window.busy)
        assert '불러오기 완료' in window.status.text(), window.status.text()
        assert window.reference.pixels == expanded.pixels
        assert (window.belt_top.value(), window.belt_bottom.value()) == (120, 680)
        assert (window.belt_left_padding.value(), window.belt_right_padding.value()) == (40, 25)
        assert not window.plotter.commands and CHECK_ROW in window.work
        result['belt_extension_preserves_side_lines_and_restores_without_wafer'] = True

        profile_path = window.profile_path()
        saved = profile_path.read_text(encoding='utf-8')
        data = json.loads(saved)
        assert data['belt_x_padding'] == [40, 25]
        validation_path = folder / 'padding-validation.json'
        for invalid, rows in (([-1, 25], data['belt_rows']), ([40.5, 25], data['belt_rows']),
                              ([40], data['belt_rows']), ([40, 25], None)):
            validation_path.write_text(json.dumps({**data, 'belt_x_padding': invalid, 'belt_rows': rows}),
                                       encoding='utf-8')
            with np.testing.assert_raises_regex(ValueError, '벨트 좌우 여유'):
                AlignmentProfile.load(validation_path, POINTS)
        validation_path.unlink()

        # Legacy profiles store only the Y bounds and the corresponding G54 points.
        del data['belt_x_padding']
        names = list(POINTS)
        for index in OUTER_ROWS:
            x, y = y_only.pixels[index]
            data['work'][names[index]] = [x / 20., y / 20.]
        profile_path.write_text(json.dumps(data), encoding='utf-8')
        window.load_profile_button.click()
        wait_for(lambda: not window.busy)
        assert '불러오기 완료' in window.status.text(), window.status.text()
        assert window.reference.pixels == y_only.pixels and window.reference.belt_x_padding == (0, 0)
        assert (window.belt_left_padding.value(), window.belt_right_padding.value()) == (0, 0)
        assert not window.plotter.commands
        window.save_profile_button.click()
        wait_for(lambda: not window.busy)
        assert '설정을 저장했습니다' in window.status.text(), window.status.text()
        assert 'belt_x_padding' not in json.loads(profile_path.read_text(encoding='utf-8'))
        profile_path.write_text(saved, encoding='utf-8')
        result['legacy_belt_profile_restores_zero_padding_without_motion'] = True
        (folder/'self_test.json').write_text(json.dumps(result,indent=2,ensure_ascii=False),encoding='utf-8')
    finally:
        if window.standalone is not None:
            window.standalone.stop()
            wait_for(lambda: not window.busy)
        window.close()
        app.processEvents()
    return 0
