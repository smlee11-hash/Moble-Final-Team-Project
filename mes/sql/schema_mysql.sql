CREATE TABLE IF NOT EXISTS recipes (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, name VARCHAR(50) NOT NULL, version INT NOT NULL DEFAULT 1,
  belt_speed_mm_s DOUBLE NOT NULL, ideal_cycle_s DOUBLE NOT NULL, params JSON, note VARCHAR(200),
  created_at DATETIME(3) NOT NULL,
  UNIQUE KEY uq_recipe_ver (name, version)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS lots (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, lot_no VARCHAR(40) NOT NULL, recipe_id BIGINT, recipe_snapshot JSON, planned_qty INT,
  status VARCHAR(12) NOT NULL, started_at DATETIME(3) NOT NULL, ended_at DATETIME(3), fed_count INT NOT NULL DEFAULT 0,
  operator VARCHAR(30), reserved_at DATETIME(3), req_id VARCHAR(40), activate_cmd_id VARCHAR(40),
  FOREIGN KEY (recipe_id) REFERENCES recipes(id),
  INDEX ix_lot_status (status),
  UNIQUE KEY uq_lot_no (lot_no)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS discs (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, lot_id BIGINT, disc_no INT, pass_no INT NOT NULL, result VARCHAR(8) NOT NULL,
  unknown_reason VARCHAR(40), state VARCHAR(12) NOT NULL, angle_deg DOUBLE, station_angle_deg DOUBLE,
  pallet_code VARCHAR(10), slot_no INT, notch_err_deg DOUBLE, inspected_at DATETIME(3) NOT NULL, finished_at DATETIME(3),
  on_hold TINYINT(1) NOT NULL DEFAULT 0, run_id VARCHAR(40), slot_angle_ok TINYINT(1), bin_estimated TINYINT(1) NOT NULL DEFAULT 0,
  cycle_id VARCHAR(40), recipe_version INT, lot_check VARCHAR(20),
  FOREIGN KEY (lot_id) REFERENCES lots(id),
  INDEX ix_disc_no_time (disc_no, inspected_at),
  INDEX ix_disc_lot (lot_id),
  INDEX ix_disc_state (state)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS die_results (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, disc_id BIGINT NOT NULL, die VARCHAR(4) NOT NULL, status VARCHAR(8) NOT NULL,
  defect_type VARCHAR(20), x_mm DOUBLE, y_mm DOUBLE, area_mm2 DOUBLE,
  FOREIGN KEY (disc_id) REFERENCES discs(id),
  INDEX ix_die_disc (disc_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS marks (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, disc_id BIGINT NOT NULL, die VARCHAR(4) NOT NULL, x_mm DOUBLE, y_mm DOUBLE, inside TINYINT(1),
  err_mm DOUBLE, skipped TINYINT(1) NOT NULL DEFAULT 0, marked_at DATETIME(3) NOT NULL, verified_at DATETIME(3),
  FOREIGN KEY (disc_id) REFERENCES discs(id),
  INDEX ix_mark_disc (disc_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS events (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, ts DATETIME(3) NOT NULL, topic VARCHAR(80) NOT NULL, equip VARCHAR(20), name VARCHAR(40) NOT NULL,
  disc_no INT, disc_id BIGINT, lot_id BIGINT, payload JSON, msg_key VARCHAR(64) NOT NULL,
  INDEX ix_event_ts (ts),
  INDEX ix_event_disc (disc_id),
  INDEX ix_event_lot (lot_id),
  UNIQUE KEY uq_event_key (msg_key)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS alarms (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, code VARCHAR(30) NOT NULL, level VARCHAR(8) NOT NULL, source VARCHAR(10) NOT NULL,
  equip VARCHAR(20), disc_no INT, lot_id BIGINT, message VARCHAR(200), raised_at DATETIME(3) NOT NULL,
  acked_at DATETIME(3), acked_by VARCHAR(30), cleared_at DATETIME(3),
  INDEX ix_alarm_open (cleared_at),
  INDEX ix_alarm_raised (raised_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS equipment_states (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, equip VARCHAR(20) NOT NULL, state VARCHAR(20) NOT NULL, e10 VARCHAR(20) NOT NULL,
  started_at DATETIME(3) NOT NULL, ended_at DATETIME(3),
  INDEX ix_eq_state (equip, ended_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS pallets (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, code VARCHAR(10) NOT NULL, dock VARCHAR(10), status VARCHAR(12) NOT NULL,
  trips INT NOT NULL DEFAULT 0, updated_at DATETIME(3) NOT NULL,
  UNIQUE KEY uq_pallet_code (code)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS pallet_slots (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, pallet_id BIGINT NOT NULL, slot_no INT NOT NULL, disc_id BIGINT NOT NULL,
  placed_at DATETIME(3) NOT NULL, emptied_at DATETIME(3),
  FOREIGN KEY (pallet_id) REFERENCES pallets(id),
  FOREIGN KEY (disc_id) REFERENCES discs(id),
  INDEX ix_slot_open (pallet_id, emptied_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS agv_tasks (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, cmd_id VARCHAR(16) NOT NULL, cmd VARCHAR(10) NOT NULL, dock VARCHAR(10) NOT NULL,
  full_pallet VARCHAR(10), spare_pallet VARCHAR(10), spare_dock VARCHAR(10), trigger_src VARCHAR(10) NOT NULL,
  status VARCHAR(16) NOT NULL, step VARCHAR(20), retries INT NOT NULL DEFAULT 0, error VARCHAR(100),
  created_at DATETIME(3) NOT NULL, sent_at DATETIME(3), acked_at DATETIME(3), done_at DATETIME(3), req_id VARCHAR(40), full_removed_at DATETIME(3),
  permit VARCHAR(12), permit_req VARCHAR(40), permit_at DATETIME(3),
  INDEX ix_agv_status (status),
  UNIQUE KEY uq_agv_cmd (cmd_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS holds (
  id BIGINT AUTO_INCREMENT PRIMARY KEY, rule_name VARCHAR(40) NOT NULL, die VARCHAR(4), lot_id BIGINT, disc_ids JSON, detail VARCHAR(200),
  cmd_id VARCHAR(16), triggered_at DATETIME(3) NOT NULL, released_at DATETIME(3), released_by VARCHAR(30), release_note VARCHAR(200),
  disc_no INT, ack_result VARCHAR(30), release_cmd_id VARCHAR(16), release_ack VARCHAR(30),
  separation VARCHAR(20), location VARCHAR(40), recovered_at DATETIME(3), recovered_by VARCHAR(30),
  INDEX ix_hold_open (released_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

