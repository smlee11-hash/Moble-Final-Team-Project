"""Qt 반복 그리기의 native 중단을 자식 프로세스로 격리해 검출한다."""
import subprocess
import sys
import textwrap


def test_repeated_native_paint_calls_do_not_abort():
    # Python <=3.11의 None 참조가 충분히 줄어들면 6.12.0 Linux 휠은 중단한다.
    # 반복 호출 자체를 검증하며 버전 문자열 검사나 테스트 생략으로 대신하지 않는다.
    script = textwrap.dedent("""
        from PySide6.QtCore import Qt
        from PySide6.QtGui import QImage, QPainter

        image = QImage(64, 64, QImage.Format.Format_ARGB32)
        painter = QPainter(image)
        for _ in range(50000):
            painter.setPen(Qt.GlobalColor.black)
            painter.drawLine(0, 0, 63, 63)
        painter.end()
        print('paint complete')
    """)
    result = subprocess.run([sys.executable, "-X", "faulthandler", "-c", script],
                            capture_output=True, text=True, timeout=30)
    assert result.returncode == 0, result.stdout + result.stderr
    assert "paint complete" in result.stdout
