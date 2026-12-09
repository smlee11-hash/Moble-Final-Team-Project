-- MES 표 12개 (SQLite). 참고용 — 표는 MES를 처음 실행할 때 자동으로 만들어집니다.
-- 다시 만들기: dotnet run --project src/WaferMes -- --print-schema > sql/schema_sqlite.sql

CREATE TABLE IF NOT EXISTS recipes (
  id INTEGER PRIMARY KEY AUTOINCREMENT, name VARCHAR(50) NOT NULL, version INT NOT NULL DEFAULT 1,
  belt_speed_mm_s DOUBLE NOT NULL, ideal_cycle_s DOUBLE NOT NULL, params TEXT, note VARCHAR(200),
  created_at TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_recipe_ver ON recipes (name, version);

CREATE TABLE IF NOT EXISTS lots (
  id INTEGER PRIMARY KEY AUTOINCREMENT, lot_no VARCHAR(40) NOT NULL, recipe_id INTEGER, recipe_snapshot TEXT, planned_qty INT,
  status VARCHAR(12) NOT NULL, started_at TEXT NOT NULL, ended_at TEXT, fed_count INT NOT NULL DEFAULT 0,
  operator VARCHAR(30), reserved_at TEXT, req_id VARCHAR(40), activate_cmd_id VARCHAR(40),
  FOREIGN KEY (recipe_id) REFERENCES recipes(id)
);
CREATE INDEX IF NOT EXISTS ix_lot_status ON lots (status);
CREATE UNIQUE INDEX IF NOT EXISTS uq_lot_no ON lots (lot_no);

CREATE TABLE IF NOT EXISTS discs (
  id INTEGER PRIMARY KEY AUTOINCREMENT, lot_id INTEGER, disc_no INT, pass_no INT NOT NULL, result VARCHAR(8) NOT NULL,
  unknown_reason VARCHAR(40), state VARCHAR(12) NOT NULL, angle_deg DOUBLE, station_angle_deg DOUBLE,
  pallet_code VARCHAR(10), slot_no INT, notch_err_deg DOUBLE, inspected_at TEXT NOT NULL, finished_at TEXT,
  on_hold INTEGER NOT NULL DEFAULT 0, run_id VARCHAR(40), slot_angle_ok INTEGER, bin_estimated INTEGER NOT NULL DEFAULT 0,
  cycle_id VARCHAR(40), recipe_version INT, lot_check VARCHAR(20),
  FOREIGN KEY (lot_id) REFERENCES lots(id)
);
CREATE INDEX IF NOT EXISTS ix_disc_no_time ON discs (disc_no, inspected_at);
CREATE INDEX IF NOT EXISTS ix_disc_lot ON discs (lot_id);
CREATE INDEX IF NOT EXISTS ix_disc_state ON discs (state);

CREATE TABLE IF NOT EXISTS die_results (
  id INTEGER PRIMARY KEY AUTOINCREMENT, disc_id INTEGER NOT NULL, die VARCHAR(4) NOT NULL, status VARCHAR(8) NOT NULL,
  defect_type VARCHAR(20), x_mm DOUBLE, y_mm DOUBLE, area_mm2 DOUBLE,
  FOREIGN KEY (disc_id) REFERENCES discs(id)
);
CREATE INDEX IF NOT EXISTS ix_die_disc ON die_results (disc_id);

CREATE TABLE IF NOT EXISTS marks (
  id INTEGER PRIMARY KEY AUTOINCREMENT, disc_id INTEGER NOT NULL, die VARCHAR(4) NOT NULL, x_mm DOUBLE, y_mm DOUBLE, inside INTEGER, result VARCHAR(12),
  err_mm DOUBLE, skipped INTEGER NOT NULL DEFAULT 0, marked_at TEXT NOT NULL, verified_at TEXT,
  FOREIGN KEY (disc_id) REFERENCES discs(id)
);
CREATE INDEX IF NOT EXISTS ix_mark_disc ON marks (disc_id);

CREATE TABLE IF NOT EXISTS events (
  id INTEGER PRIMARY KEY AUTOINCREMENT, ts TEXT NOT NULL, topic VARCHAR(80) NOT NULL, equip VARCHAR(20), name VARCHAR(40) NOT NULL,
  disc_no INT, disc_id INTEGER, lot_id INTEGER, payload TEXT, msg_key VARCHAR(64) NOT NULL, note VARCHAR(40)
);
CREATE INDEX IF NOT EXISTS ix_event_ts ON events (ts);
CREATE INDEX IF NOT EXISTS ix_event_disc ON events (disc_id);
CREATE INDEX IF NOT EXISTS ix_event_lot ON events (lot_id);
CREATE UNIQUE INDEX IF NOT EXISTS uq_event_key ON events (msg_key);

CREATE TABLE IF NOT EXISTS alarms (
  id INTEGER PRIMARY KEY AUTOINCREMENT, code VARCHAR(30) NOT NULL, level VARCHAR(8) NOT NULL, source VARCHAR(10) NOT NULL,
  equip VARCHAR(20), disc_no INT, lot_id INTEGER, message VARCHAR(200), raised_at TEXT NOT NULL,
  acked_at TEXT, acked_by VARCHAR(30), cleared_at TEXT, line_alarm_id TEXT
);
CREATE INDEX IF NOT EXISTS ix_alarm_open ON alarms (cleared_at);
CREATE INDEX IF NOT EXISTS ix_alarm_raised ON alarms (raised_at);

CREATE TABLE IF NOT EXISTS equipment_states (
  id INTEGER PRIMARY KEY AUTOINCREMENT, equip VARCHAR(20) NOT NULL, state VARCHAR(20) NOT NULL, e10 VARCHAR(20) NOT NULL,
  started_at TEXT NOT NULL, ended_at TEXT
);
CREATE INDEX IF NOT EXISTS ix_eq_state ON equipment_states (equip, ended_at);

CREATE TABLE IF NOT EXISTS pallets (
  id INTEGER PRIMARY KEY AUTOINCREMENT, code VARCHAR(10) NOT NULL, dock VARCHAR(10), status VARCHAR(12) NOT NULL,
  trips INT NOT NULL DEFAULT 0, updated_at TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_pallet_code ON pallets (code);

CREATE TABLE IF NOT EXISTS pallet_slots (
  id INTEGER PRIMARY KEY AUTOINCREMENT, pallet_id INTEGER NOT NULL, slot_no INT NOT NULL, disc_id INTEGER NOT NULL,
  placed_at TEXT NOT NULL, emptied_at TEXT,
  FOREIGN KEY (pallet_id) REFERENCES pallets(id),
  FOREIGN KEY (disc_id) REFERENCES discs(id)
);
CREATE INDEX IF NOT EXISTS ix_slot_open ON pallet_slots (pallet_id, emptied_at);

CREATE TABLE IF NOT EXISTS agv_tasks (
  id INTEGER PRIMARY KEY AUTOINCREMENT, cmd_id VARCHAR(16) NOT NULL, cmd VARCHAR(10) NOT NULL, dock VARCHAR(10) NOT NULL,
  full_pallet VARCHAR(10), spare_pallet VARCHAR(10), spare_dock VARCHAR(10), trigger_src VARCHAR(10) NOT NULL,
  status VARCHAR(16) NOT NULL, step VARCHAR(20), retries INT NOT NULL DEFAULT 0, error VARCHAR(100),
  created_at TEXT NOT NULL, sent_at TEXT, acked_at TEXT, done_at TEXT, req_id VARCHAR(40), full_removed_at TEXT
);
CREATE INDEX IF NOT EXISTS ix_agv_status ON agv_tasks (status);
CREATE UNIQUE INDEX IF NOT EXISTS uq_agv_cmd ON agv_tasks (cmd_id);

CREATE TABLE IF NOT EXISTS agv_dock_requests (
  id INTEGER PRIMARY KEY AUTOINCREMENT, task_id INTEGER NOT NULL, request_id TEXT NOT NULL, mismatch INTEGER NOT NULL DEFAULT 0, granted INTEGER NOT NULL DEFAULT 0,
  FOREIGN KEY (task_id) REFERENCES agv_tasks(id)
);
CREATE INDEX IF NOT EXISTS ix_agv_dock_task ON agv_dock_requests (task_id);
CREATE UNIQUE INDEX IF NOT EXISTS uq_agv_dock_request ON agv_dock_requests (request_id);

CREATE TABLE IF NOT EXISTS holds (
  id INTEGER PRIMARY KEY AUTOINCREMENT, rule_name VARCHAR(40) NOT NULL, die VARCHAR(4), lot_id INTEGER, disc_ids TEXT, detail VARCHAR(200),
  cmd_id VARCHAR(16), triggered_at TEXT NOT NULL, released_at TEXT, released_by VARCHAR(30), release_note VARCHAR(200),
  disc_no INT, ack_result VARCHAR(30), ack_reason VARCHAR(200), release_cmd_id VARCHAR(16), release_ack VARCHAR(30),
  release_reason VARCHAR(200), release_requested_at TEXT,
  separation VARCHAR(20), location VARCHAR(40), recovered_at TEXT, recovered_by VARCHAR(30)
);
CREATE INDEX IF NOT EXISTS ix_hold_open ON holds (released_at);
