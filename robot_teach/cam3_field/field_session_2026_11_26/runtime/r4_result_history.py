"""Recorded transfer facts for read-only H-009 RESULT? queries."""
import copy
import json
import os
from pathlib import Path
import tempfile

from r4_slot_recovery import RecoveryStore


def valid_id(value):
    return isinstance(value, str) and 0 < len(value) <= 256


class ResultHistory:
    def __init__(self, path=None):
        self.path = path
        self.records = {}
        self.storage_faults = set()
        if path is not None and path.exists():
            data = json.loads(path.read_text(encoding='utf-8'))
            if not isinstance(data, dict) or data.get('schema') != 1 or not isinstance(data.get('records'), dict):
                raise ValueError('Invalid R4 result history; inspect the file before restarting.')
            for cmd_id, record in data['records'].items():
                if (not valid_id(cmd_id) or not isinstance(record, dict)
                        or record.get('targetStatus') not in ('RUNNING', 'DONE', 'ERR', 'UNKNOWN')):
                    raise ValueError('Invalid R4 saved transfer result.')
                self.records[cmd_id] = copy.deepcopy(record)
                if record['targetStatus'] == 'RUNNING':
                    self.records[cmd_id].update(targetStatus='UNKNOWN',
                        reason='R4 restarted before a terminal result was recorded; no automatic replay.')

    @classmethod
    def for_line(cls, config, broker, port):
        old = RecoveryStore.for_line(config, broker, port).path
        return cls(old.parent.parent / 'r4_transfer_results' / old.name)

    def _save(self):
        if self.path is None:
            return
        self.path.parent.mkdir(parents=True, exist_ok=True)
        temporary = None
        try:
            with tempfile.NamedTemporaryFile(mode='w', encoding='utf-8', dir=self.path.parent,
                                             suffix='.tmp', delete=False) as output:
                temporary = Path(output.name)
                json.dump({'schema': 1, 'records': self.records}, output, ensure_ascii=False)
                output.flush()
                os.fsync(output.fileno())
            temporary.replace(self.path)
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)

    def begin(self, cmd_id):
        if cmd_id in self.records:
            raise ValueError('Previous transfer ID is recorded; query RESULT? instead of replaying PICK.')
        self.records[cmd_id] = {'targetStatus': 'RUNNING'}
        try:
            self._save()
        except OSError:
            self.records.pop(cmd_id, None)
            raise

    def update(self, cmd_id, **facts):
        record = self.records.setdefault(cmd_id, {'targetStatus': 'UNKNOWN'})
        record.update(copy.deepcopy(facts))
        try:
            self._save()
        except OSError:
            self.storage_faults.add(cmd_id)
            raise

    def query(self, cmd_id):
        record = copy.deepcopy(self.records.get(cmd_id, {'targetStatus': 'UNKNOWN',
                                   'reason': 'No recorded result for this transfer ID.'}))
        if cmd_id in self.storage_faults:
            record.update(targetStatus='UNKNOWN', reason='Transfer result persistence failed; inspect local logs.')
        return record
