"""작업 결과의 스레드 경계·처리 순서·종료 후 전달을 검증한다."""
import threading

import pytest

from robot_teach.ui.mailbox import UiMailbox


def test_worker_results_are_fifo_and_processed_by_owner_only():
    mailbox = UiMailbox()
    owner = threading.get_ident()
    delivered = []

    def worker():
        assert threading.get_ident() != owner
        for index in range(20):
            mailbox.post("step", {"index": index})
        mailbox.post("finished", {"ok": True})

    thread = threading.Thread(target=worker)
    thread.start()
    thread.join(timeout=2)
    assert not thread.is_alive()
    assert not delivered
    mailbox.drain(lambda kind, info: delivered.append((threading.get_ident(), kind, info)))
    assert all(ident == owner for ident, _, _ in delivered)
    assert [info["index"] for _, kind, info in delivered if kind == "step"] == list(range(20))
    assert delivered[-1][1:] == ("finished", {"ok": True})


def test_worker_cannot_drain_or_close_ui_mailbox():
    mailbox = UiMailbox()
    failures = []

    def worker():
        for operation in (lambda: mailbox.drain(lambda *args: None), mailbox.close):
            with pytest.raises(RuntimeError):
                operation()
            failures.append(True)

    thread = threading.Thread(target=worker)
    thread.start()
    thread.join(timeout=2)
    assert not thread.is_alive()
    assert failures == [True, True]


def test_close_discards_pending_and_late_worker_results():
    mailbox = UiMailbox()
    mailbox.post("pending", None)
    mailbox.close()
    accepted = []
    thread = threading.Thread(target=lambda: accepted.append(mailbox.post("late", None)))
    thread.start()
    thread.join(timeout=2)
    delivered = []
    mailbox.drain(lambda *args: delivered.append(args))
    assert accepted == [False]
    assert delivered == []
    mailbox.close()  # 중복 종료도 안전하다.


def test_one_tick_has_bounded_work_and_leaves_the_rest_in_order():
    mailbox = UiMailbox()
    for index in range(200):
        mailbox.post("step", index)
    delivered = []
    mailbox.drain(lambda kind, index: delivered.append(index))
    assert delivered == list(range(128))
    mailbox.drain(lambda kind, index: delivered.append(index))
    assert delivered == list(range(200))
