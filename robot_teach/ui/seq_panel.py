"""시퀀스 탭: 목록·단계 편집 + 실행(한 단계씩 / 끝까지 / 속도 비율 / 중지)."""
from __future__ import annotations

import threading

from PySide6.QtCore import Qt, QTimer
from PySide6.QtGui import QColor
from PySide6.QtWidgets import (QComboBox, QGridLayout, QHBoxLayout, QInputDialog, QLabel, QListWidget, QMessageBox,
                               QPushButton, QTableWidget, QTableWidgetItem, QVBoxLayout, QWidget, QHeaderView)

from ..poses import StoreError
from ..sequences import SequenceRunner, SequenceStore, describe, step_kind
from .mailbox import UiMailbox

RATIOS = [("10 %", 0.1), ("25 %", 0.25), ("50 %", 0.5), ("100 %", 1.0)]


class SeqPanel(QWidget):
    def __init__(self, win, store: SequenceStore):
        super().__init__()
        self.win = win
        self.store = store
        self._events = UiMailbox()
        self.runner = SequenceRunner(win.cfg, win.robot, win.poses, store,
                                     on_event=self._events.post)
        self._busy = False
        self._failed = False

        h = QHBoxLayout(self)
        # 왼쪽: 시퀀스 목록
        lv = QVBoxLayout()
        lv.addWidget(QLabel("시퀀스"))
        self.lst = QListWidget()
        self.lst.setFocusPolicy(Qt.FocusPolicy.ClickFocus)
        self.lst.currentTextChanged.connect(self._show_steps)
        lv.addWidget(self.lst, 1)
        g = QGridLayout()
        for i, (t, fn) in enumerate([("새로…", self.new), ("복사…", self.copy), ("이름…", self.rename),
                                     ("메모…", self.memo), ("삭제", self.delete)]):
            b = QPushButton(t)
            b.clicked.connect(fn)
            g.addWidget(b, i // 3, i % 3)
        lv.addLayout(g)
        h.addLayout(lv, 1)

        # 가운데: 단계
        mv = QVBoxLayout()
        self.lbl_memo = QLabel("")
        self.lbl_memo.setWordWrap(True)
        mv.addWidget(self.lbl_memo)
        self.steps = QTableWidget(0, 2)
        self.steps.setHorizontalHeaderLabels(["#", "단계"])
        self.steps.verticalHeader().setVisible(False)
        self.steps.setSelectionBehavior(QTableWidget.SelectionBehavior.SelectRows)
        self.steps.setSelectionMode(QTableWidget.SelectionMode.SingleSelection)
        self.steps.setEditTriggers(QTableWidget.EditTrigger.NoEditTriggers)
        self.steps.setFocusPolicy(Qt.FocusPolicy.ClickFocus)
        self.steps.horizontalHeader().setSectionResizeMode(1, QHeaderView.ResizeMode.Stretch)
        self.steps.doubleClicked.connect(lambda _: self.edit_step())
        mv.addWidget(self.steps, 1)
        self.lbl_prob = QLabel("")
        self.lbl_prob.setStyleSheet("color:#d93025;")
        self.lbl_prob.setWordWrap(True)
        mv.addWidget(self.lbl_prob)
        g2 = QGridLayout()
        for i, (t, fn) in enumerate([("+ 자세 이동", lambda: self.add_step("move")), ("+ 그리퍼", lambda: self.add_step("gripper")),
                                     ("+ 대기", lambda: self.add_step("wait")), ("+ 시퀀스", lambda: self.add_step("sequence")),
                                     ("수정", self.edit_step), ("위로", lambda: self.move_step(-1)),
                                     ("아래로", lambda: self.move_step(1)), ("단계 삭제", self.del_step)]):
            b = QPushButton(t)
            b.clicked.connect(fn)
            g2.addWidget(b, i // 4, i % 4)
        mv.addLayout(g2)
        h.addLayout(mv, 2)

        # 오른쪽: 실행
        rv = QVBoxLayout()
        rv.addWidget(QLabel("실행"))
        rv.addWidget(QLabel("속도 비율 (단계 속도 × 비율)"))
        self.cmb_ratio = QComboBox()
        for t, _ in RATIOS:
            self.cmb_ratio.addItem(t)
        self.cmb_ratio.setCurrentIndex(1)
        rv.addWidget(self.cmb_ratio)
        self.btn_step = QPushButton("한 단계 실행")
        self.btn_step.clicked.connect(lambda: self.run(step=True))
        self.btn_all = QPushButton("끝까지 실행")
        self.btn_all.clicked.connect(lambda: self.run(step=False))
        self.btn_restart = QPushButton("처음부터")
        self.btn_restart.clicked.connect(self.restart)
        self.btn_halt = QPushButton("중지 (Space)")
        self.btn_halt.setStyleSheet("background:#d93025;color:white;font-weight:bold;")
        self.btn_halt.clicked.connect(self.runner.stop)
        for b in (self.btn_step, self.btn_all, self.btn_restart, self.btn_halt):
            rv.addWidget(b)
        self.lbl_run = QLabel("대기")
        self.lbl_run.setWordWrap(True)
        self.lbl_run.setMinimumWidth(220)
        rv.addWidget(self.lbl_run)
        self.run_list = QListWidget()
        self.run_list.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        rv.addWidget(self.run_list, 1)
        h.addLayout(rv, 1)
        self._event_timer = QTimer(self)
        self._event_timer.timeout.connect(self._drain_events)
        self._event_timer.start(50)
        self.refresh()

    # ---------- 목록 ----------
    def refresh(self, select: str | None = None):
        cur = select or self.current()
        self.lst.blockSignals(True)
        self.lst.clear()
        for n in self.store.names():
            self.lst.addItem(n)
        self.lst.blockSignals(False)
        names = self.store.names()
        if names:
            self.lst.setCurrentRow(names.index(cur) if cur in names else 0)
        self._show_steps(self.current())

    def current(self) -> str | None:
        it = self.lst.currentItem()
        return it.text() if it else None

    def _show_steps(self, name):
        self.steps.setRowCount(0)
        if not name or name not in self.store:
            self.lbl_memo.setText("")
            self.lbl_prob.setText("")
            return
        s = self.store.get(name)
        self.lbl_memo.setText(s.memo)
        for i, st in enumerate(s.steps, 1):
            r = self.steps.rowCount()
            self.steps.insertRow(r)
            self.steps.setItem(r, 0, QTableWidgetItem(str(i)))
            self.steps.setItem(r, 1, QTableWidgetItem(describe(st)))
        probs = self.store.problems(name)
        self.lbl_prob.setText(("⚠ " + " / ".join(probs)) if probs else "")

    def _err(self, e):
        QMessageBox.warning(self, "시퀀스", str(e))

    def _sel_step(self) -> int | None:
        rows = self.steps.selectionModel().selectedRows()
        return rows[0].row() if rows else None

    def _save_steps(self, name, steps, select=None):
        s = self.store.get(name)
        self.store.put(name, steps, s.memo, overwrite=True)
        self._show_steps(name)
        if select is not None and 0 <= select < self.steps.rowCount():
            self.steps.selectRow(select)

    # ---------- 시퀀스 편집 ----------
    def new(self):
        n, ok = QInputDialog.getText(self, "새 시퀀스", "이름 (예: 팔레트A_칸2_놓기)")
        if ok:
            try:
                self.store.put(n, [])
                self.refresh(n.strip())
            except StoreError as e:
                self._err(e)

    def copy(self):
        n = self.current()
        if not n:
            return
        new, ok = QInputDialog.getText(self, "복사", f"'{n}' 복사본 이름", text=n + "_복사")
        if ok:
            try:
                self.store.copy(n, new)
                self.refresh(new.strip())
            except StoreError as e:
                self._err(e)

    def rename(self):
        n = self.current()
        if not n:
            return
        new, ok = QInputDialog.getText(self, "이름 바꾸기", f"'{n}' 의 새 이름", text=n)
        if ok and new.strip() != n:
            try:
                self.store.rename(n, new)
                self.refresh(new.strip())
            except StoreError as e:
                self._err(e)

    def memo(self):
        n = self.current()
        if not n:
            return
        m, ok = QInputDialog.getText(self, "메모", f"'{n}' 메모", text=self.store.get(n).memo)
        if ok:
            s = self.store.get(n)
            self.store.put(n, s.steps, m, overwrite=True)
            self.refresh(n)

    def delete(self):
        n = self.current()
        if n and QMessageBox.question(self, "삭제", f"시퀀스 '{n}' 를 지울까요?") == QMessageBox.StandardButton.Yes:
            try:
                self.store.delete(n)
                self.refresh()
            except StoreError as e:
                self._err(e)

    # ---------- 단계 편집 ----------
    def _ask_step(self, kind: str, old: dict | None = None) -> dict | None:
        if kind == "move":
            names = self.win.poses.names()
            if not names:
                self._err("저장한 자세가 없습니다. 자세 탭에서 먼저 저장하세요")
                return None
            cur = names.index(old["move"]) if old and old.get("move") in names else 0
            p, ok = QInputDialog.getItem(self, "자세 이동", "자세", names, cur, False)
            if not ok:
                return None
            sp, ok = QInputDialog.getInt(self, "속도", "속도 % (0 = 기본 속도)", int((old or {}).get("speed") or 0), 0, 100)
            if not ok:
                return None
            return {"move": p, "speed": sp} if sp else {"move": p}
        if kind == "gripper":
            items = ["open (열기)", "close (닫기)", "값 지정 (0~100)"]
            v = (old or {}).get("gripper", "open")
            cur = 0 if v == "open" else 1 if v == "close" else 2
            c, ok = QInputDialog.getItem(self, "그리퍼", "동작", items, cur, False)
            if not ok:
                return None
            if c.startswith("open"):
                return {"gripper": "open"}
            if c.startswith("close"):
                return {"gripper": "close"}
            val, ok = QInputDialog.getInt(self, "그리퍼 값", "0~100", v if isinstance(v, int) else 50, 0, 100)
            return {"gripper": val} if ok else None
        if kind == "wait":
            s, ok = QInputDialog.getDouble(self, "대기", "초", float((old or {}).get("wait", 0.5)), 0, 60, 1)
            return {"wait": s} if ok else None
        others = [n for n in self.store.names() if n != self.current()]
        if not others:
            self._err("부를 다른 시퀀스가 없습니다")
            return None
        cur = others.index(old["sequence"]) if old and old.get("sequence") in others else 0
        n, ok = QInputDialog.getItem(self, "시퀀스 끼워 넣기", "시퀀스", others, cur, False)
        return {"sequence": n} if ok else None

    def add_step(self, kind):
        name = self.current()
        if not name:
            return self._err("시퀀스를 먼저 고르거나 새로 만드세요")
        st = self._ask_step(kind)
        if st is None:
            return
        steps = list(self.store.get(name).steps)
        i = self._sel_step()
        pos = len(steps) if i is None else i + 1
        steps.insert(pos, st)
        try:
            self._save_steps(name, steps, pos)
        except StoreError as e:
            self._err(e)

    def edit_step(self):
        name, i = self.current(), self._sel_step()
        if name is None or i is None:
            return
        steps = list(self.store.get(name).steps)
        st = self._ask_step(step_kind(steps[i]), steps[i])
        if st is not None:
            steps[i] = st
            self._save_steps(name, steps, i)

    def move_step(self, d):
        name, i = self.current(), self._sel_step()
        if name is None or i is None:
            return
        steps = list(self.store.get(name).steps)
        j = i + d
        if 0 <= j < len(steps):
            steps[i], steps[j] = steps[j], steps[i]
            self._save_steps(name, steps, j)

    def del_step(self):
        name, i = self.current(), self._sel_step()
        if name is None or i is None:
            return
        steps = list(self.store.get(name).steps)
        del steps[i]
        self._save_steps(name, steps, min(i, len(steps) - 1))

    # ---------- 실행 ----------
    def ratio(self) -> float:
        return RATIOS[self.cmb_ratio.currentIndex()][1]

    def restart(self):
        if not self._busy:
            self.runner.steps = []
            self.runner.name = None
            self.lbl_run.setText("처음부터 다시 실행합니다")
            self.run_list.clear()

    def run(self, step: bool, confirm: bool = True):
        if self._busy:
            return
        name = self.current()
        if not name:
            return self._err("실행할 시퀀스를 고르세요")
        fresh = self.runner.name != name or self.runner.finished or not self.runner.steps
        if fresh:
            r = self.runner.load(name, self.ratio())
            if not r.ok:
                return self._err(r.message)
            self._drain_events()  # load의 화면 갱신은 작업 스레드를 시작하기 전에 처리
        else:
            self.runner.ratio = self.ratio()
        if not step and confirm:
            left = len(self.runner.steps) - self.runner.index
            if QMessageBox.question(self, "끝까지 실행",
                                    f"'{name}' 남은 {left}단계를 속도 ×{self.ratio():g} 로 실행합니다.\n"
                                    f"주변에 사람·물건이 없는지 확인하세요. 멈추려면 Space.") != QMessageBox.StandardButton.Yes:
                return
        self._busy = True
        self._set_buttons()
        fn = self.runner.run_next if step else self.runner.run_all
        post = self._events.post

        def work():
            res = fn()
            post("finished", {"ok": res.ok, "message": res.message, "step": step})

        threading.Thread(target=work, name="sequence-run", daemon=True).start()

    def _drain_events(self):
        self._events.drain(self._on_event)

    def shutdown(self):
        self._event_timer.stop()
        self._events.close()
        if self._busy:
            self.runner.stop()

    def _set_buttons(self):
        for b in (self.btn_step, self.btn_all, self.btn_restart):
            b.setEnabled(not self._busy)

    def _on_event(self, kind: str, info: dict):
        if kind == "loaded":
            self.run_list.clear()
            for seq, no, st in self.runner.steps:
                self.run_list.addItem(f"{seq} {no}. {describe(st)}")
            self.lbl_run.setText(f"'{info['name']}' 준비 · {info['total']}단계")
        elif kind == "step":
            i = info["index"]
            self.lbl_run.setText(f"{i + 1}/{len(self.runner.steps)} 실행 중: {info['text']}")
            it = self.run_list.item(i)
            if it:
                it.setBackground(QColor("#fef7e0"))
                self.run_list.scrollToItem(it)
        elif kind == "step_done":
            it = self.run_list.item(info["index"])
            if it:
                it.setBackground(QColor("#e6f4ea"))
        elif kind == "failed":
            it = self.run_list.item(info["index"])
            if it:
                it.setBackground(QColor("#fce8e6"))
        elif kind == "finished":
            self._busy = False
            self._set_buttons()
            if info["ok"]:
                if self.runner.finished:
                    self.lbl_run.setText(f"완료: '{self.runner.name}' {len(self.runner.steps)}단계")
                else:
                    self.lbl_run.setText(f"{self.runner.index}/{len(self.runner.steps)} 끝 · 다음 단계를 누르세요")
            else:
                self.lbl_run.setText("■ " + info["message"] + "\n(원인을 고친 뒤 '한 단계 실행'으로 이 단계부터 다시, 또는 '처음부터')")
                self.win.status(info["message"])
