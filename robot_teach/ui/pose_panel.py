"""자세 탭: 저장·목록·이동·덮어쓰기·이름 바꾸기·복사·메모·삭제 (poses.yaml 에 바로 저장)."""
from __future__ import annotations

from PySide6.QtCore import Qt
from PySide6.QtGui import QColor
from PySide6.QtWidgets import (QGridLayout, QHeaderView, QInputDialog, QMessageBox, QPushButton, QTableWidget,
                               QTableWidgetItem, QVBoxLayout, QWidget)

from ..poses import PoseStore, StoreError


class PosePanel(QWidget):
    COLS = ["이름", "J1", "J2", "J3", "J4", "J5", "J6", "그리퍼", "만든 곳", "메모", "수정"]

    def __init__(self, win, store: PoseStore):
        super().__init__()
        self.win = win            # TeachWindow
        self.store = store
        v = QVBoxLayout(self)
        self.table = QTableWidget(0, len(self.COLS))
        self.table.setHorizontalHeaderLabels(self.COLS)
        self.table.verticalHeader().setVisible(False)
        self.table.setSelectionBehavior(QTableWidget.SelectionBehavior.SelectRows)
        self.table.setSelectionMode(QTableWidget.SelectionMode.SingleSelection)
        self.table.setEditTriggers(QTableWidget.EditTrigger.NoEditTriggers)
        self.table.setFocusPolicy(Qt.FocusPolicy.ClickFocus)
        hh = self.table.horizontalHeader()
        hh.setSectionResizeMode(QHeaderView.ResizeMode.ResizeToContents)
        hh.setStretchLastSection(False)
        hh.setSectionResizeMode(9, QHeaderView.ResizeMode.Stretch)
        self.table.doubleClicked.connect(lambda _: self.to_inputs())
        v.addWidget(self.table, 1)
        g = QGridLayout()
        btns = [("현재 자세 저장…", self.save_new), ("선택 덮어쓰기 (현재 각도로)", self.overwrite),
                ("선택 자세로 이동", self.move), ("입력칸으로 가져오기", self.to_inputs),
                ("이름 바꾸기…", self.rename), ("복사…", self.copy), ("메모…", self.memo), ("삭제", self.delete)]
        for i, (t, fn) in enumerate(btns):
            b = QPushButton(t)
            b.clicked.connect(fn)
            g.addWidget(b, i // 4, i % 4)
        v.addLayout(g)
        self.refresh()

    # ---- 목록 ----
    def refresh(self, select: str | None = None):
        cur = select or self.selected()
        self.table.setRowCount(0)
        for name, p in self.store.poses.items():
            r = self.table.rowCount()
            self.table.insertRow(r)
            vals = [name] + [f"{a:.1f}" for a in p.angles] + [
                "–" if p.gripper is None else str(p.gripper), "실물" if p.source == "real" else "가상", p.memo, p.updated[5:16]]
            for c, val in enumerate(vals):
                it = QTableWidgetItem(val)
                if c == 8 and p.source != "real":
                    it.setForeground(QColor("#b06000"))
                    it.setToolTip("가상 로봇에서 만든 자세 — 실물 로봇에서는 움직이지 않습니다")
                self.table.setItem(r, c, it)
            if name == cur:
                self.table.selectRow(r)
        self.win.on_poses_changed()

    def selected(self) -> str | None:
        rows = self.table.selectionModel().selectedRows() if self.table.selectionModel() else []
        return self.table.item(rows[0].row(), 0).text() if rows else None

    def _need(self) -> str | None:
        n = self.selected()
        if not n:
            self.win.status("자세를 먼저 고르세요")
        return n

    def _err(self, e: Exception):
        QMessageBox.warning(self, "자세", str(e))

    def _source(self) -> str:
        return "dry_run" if self.win.robot.driver.kind == "dry_run" else "real"

    # ---- 조작 ----
    def save_new(self):
        a = self.win.robot.current_angles()
        if not a:
            return self.win.status("현재 각도를 읽지 못했습니다 (연결 확인)")
        name, ok = QInputDialog.getText(self, "현재 자세 저장", f"자세 이름 (예: 받침_위)\n현재 각도 {[round(x, 1) for x in a]}")
        if not ok:
            return
        memo, _ = QInputDialog.getText(self, "메모", "메모 (비워도 됨)")
        try:
            overwrite = False
            if name.strip() in self.store:
                if QMessageBox.question(self, "덮어쓰기", f"'{name.strip()}' 가 이미 있습니다. 덮어쓸까요?") != QMessageBox.StandardButton.Yes:
                    return
                overwrite = True
            self.store.put(name, a, self.win.robot.current_coords(), self.win.robot.gripper_value(), memo,
                           self._source(), overwrite)
            self.win.robot.log(f"자세 저장: {name.strip()} {[round(x, 1) for x in a]}")
            self.refresh(name.strip())
        except StoreError as e:
            self._err(e)

    def overwrite(self):
        n = self._need()
        if not n:
            return
        a = self.win.robot.current_angles()
        if not a:
            return self.win.status("현재 각도를 읽지 못했습니다")
        old = self.store.get(n).angles
        if QMessageBox.question(self, "덮어쓰기", f"'{n}' 를 현재 각도로 바꿉니다.\n이전 {[round(x, 1) for x in old]}\n새로 "
                                                  f"{[round(x, 1) for x in a]}") != QMessageBox.StandardButton.Yes:
            return
        try:
            self.store.put(n, a, self.win.robot.current_coords(), self.win.robot.gripper_value(), None, self._source(), True)
            self.win.robot.log(f"자세 덮어쓰기: {n}")
            self.refresh(n)
        except StoreError as e:
            self._err(e)

    def move(self):
        n = self._need()
        if not n:
            return
        p = self.store.get(n)
        if self.win.robot.driver.kind != "dry_run" and p.source != "real":
            return self._err(StoreError(f"'{n}' 는 가상 로봇에서 만든 자세라 실물에서 움직이지 않습니다. 실물에서 다시 티칭하세요"))
        self.win.move_with_confirm(p.angles, f"자세 {n}")

    def to_inputs(self):
        n = self._need()
        if n:
            self.win.set_inputs(self.store.get(n).angles)
            self.win.status(f"'{n}' 각도를 입력칸에 넣었습니다 ([입력 각도로 이동]으로 움직임)")

    def rename(self):
        n = self._need()
        if not n:
            return
        new, ok = QInputDialog.getText(self, "이름 바꾸기", f"'{n}' 의 새 이름", text=n)
        if ok and new.strip() != n:
            try:
                self.store.rename(n, new)
                used = [s for s, q in self.win.seqs.seqs.items() if any(st.get("move") == n for st in q.steps)]
                if used:
                    QMessageBox.information(self, "주의", f"시퀀스 {', '.join(used)} 가 옛 이름 '{n}' 를 씁니다. 시퀀스 탭에서 고치세요.")
                self.refresh(new.strip())
            except StoreError as e:
                self._err(e)

    def copy(self):
        n = self._need()
        if not n:
            return
        new, ok = QInputDialog.getText(self, "복사", f"'{n}' 복사본 이름", text=n + "_복사")
        if ok:
            try:
                self.store.copy(n, new)
                self.refresh(new.strip())
            except StoreError as e:
                self._err(e)

    def memo(self):
        n = self._need()
        if not n:
            return
        m, ok = QInputDialog.getText(self, "메모", f"'{n}' 메모", text=self.store.get(n).memo)
        if ok:
            self.store.set_memo(n, m)
            self.refresh(n)

    def delete(self):
        n = self._need()
        if not n:
            return
        used = [s for s, q in self.win.seqs.seqs.items() if any(st.get("move") == n for st in q.steps)]
        warn = f"\n\n이 자세를 쓰는 시퀀스: {', '.join(used)}" if used else ""
        if QMessageBox.question(self, "삭제", f"자세 '{n}' 를 지울까요?{warn}\n(직전 파일은 poses.yaml.bak 에 남습니다)") \
                == QMessageBox.StandardButton.Yes:
            self.store.delete(n)
            self.refresh()
