"""팔 그림: 옆에서 본 모습(팔이 향한 방향 기준) + 위에서 본 모습. 관절 위치는 kinematics.fk."""
from __future__ import annotations

import math

from PySide6.QtCore import QPointF, QRectF, Qt
from PySide6.QtGui import QColor, QFont, QPainter, QPen
from PySide6.QtWidgets import QWidget

from .. import kinematics

LINK = QColor("#3c4043")
JOINT = QColor("#1a73e8")
TIP = QColor("#d93025")
GRID = QColor("#dadce0")


class ArmView(QWidget):
    def __init__(self):
        super().__init__()
        self.setMinimumSize(520, 300)
        self.angles = [0.0] * 6
        self.gripper = None
        self.status = ""

    def set_state(self, angles, gripper=None, status: str = ""):
        if angles:
            self.angles = list(angles)
        self.gripper = gripper
        self.status = status
        self.update()

    def paintEvent(self, _):
        qp = QPainter(self)
        qp.setRenderHint(QPainter.RenderHint.Antialiasing)
        qp.fillRect(self.rect(), QColor("white"))
        _, pts = kinematics.fk(self.angles)
        w, h = self.width(), self.height()
        half = w / 2
        th = math.radians(self.angles[0])
        # 옆에서: 가로 = J1 이 향한 방향으로의 거리, 세로 = 높이
        side = [(p[0] * math.cos(th) + p[1] * math.sin(th), p[2]) for p in pts]
        top = [(p[0], p[1]) for p in pts]
        self._panel(qp, QRectF(0, 0, half, h), side, "옆에서 (팔 방향 · 높이)", ground=True, rng=(-300, 300, -60, 460))
        self._panel(qp, QRectF(half, 0, half, h), top, "위에서 (X · Y)", ground=False, rng=(-300, 300, -300, 300))
        if self.status:
            qp.setPen(QColor("#d93025"))
            qp.setFont(QFont("Malgun Gothic", 11, QFont.Weight.Bold))
            qp.drawText(QRectF(0, h - 26, w, 24), Qt.AlignmentFlag.AlignCenter, self.status)

    def _panel(self, qp: QPainter, r: QRectF, pts2d, title, ground, rng):
        x0, x1, y0, y1 = rng
        m = 24
        k = min((r.width() - 2 * m) / (x1 - x0), (r.height() - 2 * m - 20) / (y1 - y0))
        cx = r.left() + r.width() / 2 - (x0 + x1) / 2 * k
        cy = r.top() + 20 + m + y1 * k

        def P(x, y):
            return QPointF(cx + x * k, cy - y * k)

        qp.setPen(QColor("#5f6368"))
        qp.setFont(QFont("Malgun Gothic", 9))
        qp.drawText(QRectF(r.left(), r.top() + 2, r.width(), 18), Qt.AlignmentFlag.AlignCenter, title)
        qp.setPen(QPen(GRID, 1))
        step = 100
        for gx in range(int(x0 // step) * step, int(x1) + 1, step):
            qp.drawLine(P(gx, y0), P(gx, y1))
        for gy in range(int(y0 // step) * step, int(y1) + 1, step):
            qp.drawLine(P(x0, gy), P(x1, gy))
        if ground:
            qp.setPen(QPen(QColor("#9aa0a6"), 3))
            qp.drawLine(P(x0, 0), P(x1, 0))
            qp.fillRect(QRectF(P(-45, 0), P(45, -40)), QColor("#e8eaed"))
        else:
            qp.setPen(QPen(QColor("#9aa0a6"), 1))
            qp.setBrush(QColor("#e8eaed"))
            qp.drawEllipse(P(0, 0), 45 * k, 45 * k)
        qp.setBrush(Qt.BrushStyle.NoBrush)
        qp.setPen(QPen(LINK, 7, Qt.PenStyle.SolidLine, Qt.PenCapStyle.RoundCap))
        for a, b in zip(pts2d[:-1], pts2d[1:]):
            qp.drawLine(P(*a), P(*b))
        qp.setFont(QFont("Malgun Gothic", 8))
        # pts[i] = i번째 관절 축 위치 (J1·J2 는 같은 점), 마지막 = 손끝(J6 플랜지)
        for i in range(2, 6):
            p = pts2d[i]
            qp.setBrush(JOINT)
            qp.setPen(Qt.PenStyle.NoPen)
            qp.drawEllipse(P(*p), 5, 5)
            qp.setPen(JOINT)
            qp.drawText(P(*p) + QPointF(7, -6), "J1·J2" if i == 2 else f"J{i}")
        qp.setBrush(TIP)
        qp.setPen(Qt.PenStyle.NoPen)
        qp.drawEllipse(P(*pts2d[-1]), 6, 6)
