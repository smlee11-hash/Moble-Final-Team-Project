using System.Data;
using System.Data.Common;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;

namespace WaferMes.Data;

/// <summary>DB 연결 + 표 만들기 + 처음 데이터. SQLite 파일 하나 (MES와 AGV 배차 프로그램이 같은 파일 사용).</summary>
public sealed class Db
{
    private readonly string _cs;

    static Db()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;   // disc_no ↔ DiscNo
        SqlMapper.AddTypeHandler(new SqliteDateTimeHandler());
        SqlMapper.AddTypeHandler(new SqliteNullableDateTimeHandler());
    }

    public Db(DatabaseOptions o)
    {
        _cs = new SqliteConnectionStringBuilder { DataSource = o.SqliteFile, DefaultTimeout = 10 }.ToString();
    }

    public string Describe => "SQLite " + Path.GetFullPath(new SqliteConnectionStringBuilder(_cs).DataSource);

    public DbConnection Open()
    {
        var c = new SqliteConnection(_cs);
        c.Open();
        c.Execute("PRAGMA busy_timeout=5000;");
        return c;
    }

    /// <summary>읽기용 트랜잭션 (SQLite: 쓰기 잠금 없이 시작 → 조회가 기록을 막지 않음)</summary>
    public Tx Begin() => new(this, write: false);
    /// <summary>쓰기용 트랜잭션 (SQLite: 처음부터 쓰기 잠금 → 중간에 잠금 다툼 없음)</summary>
    public Tx BeginWrite() => new(this, write: true);

    // ───────────── 표 정의 ─────────────
    private sealed record Table(string Name, string Columns, string[] Indexes, string[] Uniques);

    private IEnumerable<Table> Tables()
    {
        const string pk = "INTEGER PRIMARY KEY AUTOINCREMENT", id = "INTEGER", dt = "TEXT", json = "TEXT", b = "INTEGER";
        string fk(string col, string table) => $",\n  FOREIGN KEY ({col}) REFERENCES {table}(id)";

        yield return new("recipes", $"""
          id {pk}, name VARCHAR(50) NOT NULL, version INT NOT NULL DEFAULT 1,
          belt_speed_mm_s DOUBLE NOT NULL, ideal_cycle_s DOUBLE NOT NULL, params {json}, note VARCHAR(200),
          created_at {dt} NOT NULL
        """, [], ["uq_recipe_ver(name, version)"]);
        yield return new("lots", $"""
          id {pk}, lot_no VARCHAR(40) NOT NULL, recipe_id {id}, recipe_snapshot {json}, planned_qty INT,
          status VARCHAR(12) NOT NULL, started_at {dt} NOT NULL, ended_at {dt}, fed_count INT NOT NULL DEFAULT 0,
          operator VARCHAR(30), reserved_at {dt}, req_id VARCHAR(40), activate_cmd_id VARCHAR(40){fk("recipe_id", "recipes")}
        """, ["ix_lot_status(status)"], ["uq_lot_no(lot_no)"]);
        yield return new("discs", $"""
          id {pk}, lot_id {id}, disc_no INT, pass_no INT NOT NULL, result VARCHAR(8) NOT NULL,
          unknown_reason VARCHAR(40), state VARCHAR(12) NOT NULL, angle_deg DOUBLE, station_angle_deg DOUBLE,
          pallet_code VARCHAR(10), slot_no INT, notch_err_deg DOUBLE, inspected_at {dt} NOT NULL, finished_at {dt},
          on_hold {b} NOT NULL DEFAULT 0, run_id VARCHAR(40), slot_angle_ok {b}, bin_estimated {b} NOT NULL DEFAULT 0,
          cycle_id VARCHAR(40), recipe_version INT, lot_check VARCHAR(20){fk("lot_id", "lots")}
        """, ["ix_disc_no_time(disc_no, inspected_at)", "ix_disc_lot(lot_id)", "ix_disc_state(state)"], []);
        yield return new("die_results", $"""
          id {pk}, disc_id {id} NOT NULL, die VARCHAR(4) NOT NULL, status VARCHAR(8) NOT NULL,
          defect_type VARCHAR(20), x_mm DOUBLE, y_mm DOUBLE, area_mm2 DOUBLE{fk("disc_id", "discs")}
        """, ["ix_die_disc(disc_id)"], []);
        yield return new("marks", $"""
          id {pk}, disc_id {id} NOT NULL, die VARCHAR(4) NOT NULL, x_mm DOUBLE, y_mm DOUBLE, inside {b}, result VARCHAR(12),
          err_mm DOUBLE, skipped {b} NOT NULL DEFAULT 0, marked_at {dt} NOT NULL, verified_at {dt}{fk("disc_id", "discs")}
        """, ["ix_mark_disc(disc_id)"], []);
        yield return new("events", $"""
          id {pk}, ts {dt} NOT NULL, topic VARCHAR(80) NOT NULL, equip VARCHAR(20), name VARCHAR(40) NOT NULL,
          disc_no INT, disc_id {id}, lot_id {id}, payload {json}, msg_key VARCHAR(64) NOT NULL, note VARCHAR(40)
        """, ["ix_event_ts(ts)", "ix_event_disc(disc_id)", "ix_event_lot(lot_id)"], ["uq_event_key(msg_key)"]);
        yield return new("alarms", $"""
          id {pk}, code VARCHAR(30) NOT NULL, level VARCHAR(8) NOT NULL, source VARCHAR(10) NOT NULL,
          equip VARCHAR(20), disc_no INT, lot_id {id}, message VARCHAR(200), raised_at {dt} NOT NULL,
          acked_at {dt}, acked_by VARCHAR(30), cleared_at {dt}, line_alarm_id TEXT
        """, ["ix_alarm_open(cleared_at)", "ix_alarm_raised(raised_at)"], []);
        yield return new("equipment_states", $"""
          id {pk}, equip VARCHAR(20) NOT NULL, state VARCHAR(20) NOT NULL, e10 VARCHAR(20) NOT NULL,
          started_at {dt} NOT NULL, ended_at {dt}
        """, ["ix_eq_state(equip, ended_at)"], []);
        yield return new("pallets", $"""
          id {pk}, code VARCHAR(10) NOT NULL, dock VARCHAR(10), status VARCHAR(12) NOT NULL,
          trips INT NOT NULL DEFAULT 0, updated_at {dt} NOT NULL
        """, [], ["uq_pallet_code(code)"]);
        yield return new("pallet_slots", $"""
          id {pk}, pallet_id {id} NOT NULL, slot_no INT NOT NULL, disc_id {id} NOT NULL,
          placed_at {dt} NOT NULL, emptied_at {dt}{fk("pallet_id", "pallets")}{fk("disc_id", "discs")}
        """, ["ix_slot_open(pallet_id, emptied_at)"], []);
        yield return new("agv_tasks", $"""
          id {pk}, cmd_id VARCHAR(16) NOT NULL, cmd VARCHAR(10) NOT NULL, dock VARCHAR(10) NOT NULL,
          full_pallet VARCHAR(10), spare_pallet VARCHAR(10), spare_dock VARCHAR(10), trigger_src VARCHAR(10) NOT NULL,
          status VARCHAR(16) NOT NULL, step VARCHAR(20), retries INT NOT NULL DEFAULT 0, error VARCHAR(100),
          created_at {dt} NOT NULL, sent_at {dt}, acked_at {dt}, done_at {dt}, req_id VARCHAR(40), full_removed_at {dt}
        """, ["ix_agv_status(status)"], ["uq_agv_cmd(cmd_id)"]);
        yield return new("agv_dock_requests", $"""
          id {pk}, task_id {id} NOT NULL, request_id TEXT NOT NULL, mismatch {b} NOT NULL DEFAULT 0, granted {b} NOT NULL DEFAULT 0{fk("task_id", "agv_tasks")}
        """, ["ix_agv_dock_task(task_id)"], ["uq_agv_dock_request(request_id)"]);
        yield return new("holds", $"""
          id {pk}, rule_name VARCHAR(40) NOT NULL, die VARCHAR(4), lot_id {id}, disc_ids {json}, detail VARCHAR(200),
          cmd_id VARCHAR(16), triggered_at {dt} NOT NULL, released_at {dt}, released_by VARCHAR(30), release_note VARCHAR(200),
          disc_no INT, ack_result VARCHAR(30), ack_reason VARCHAR(200), release_cmd_id VARCHAR(16), release_ack VARCHAR(30),
          release_reason VARCHAR(200), release_requested_at {dt},
          separation VARCHAR(20), location VARCHAR(40), recovered_at {dt}, recovered_by VARCHAR(30)
        """, ["ix_hold_open(released_at)"], []);
    }

    /// <summary>CREATE TABLE 문 전체 (sql/schema_sqlite.sql 만들 때도 사용)</summary>
    public string SchemaSql()
    {
        var sb = new StringBuilder();
        foreach (var t in Tables())
        {
            var cols = string.Join("\n", t.Columns.Trim().Split('\n').Select(l => "  " + l.Trim()));
            sb.Append($"CREATE TABLE IF NOT EXISTS {t.Name} (\n{cols}\n);\n");
            foreach (var i in t.Indexes) sb.Append($"CREATE INDEX IF NOT EXISTS {IxName(i)} ON {t.Name} {IxCols(i)};\n");
            foreach (var u in t.Uniques) sb.Append($"CREATE UNIQUE INDEX IF NOT EXISTS {IxName(u)} ON {t.Name} {IxCols(u)};\n");
            sb.Append('\n');
        }
        return sb.ToString();

        static string IxName(string s) => s[..s.IndexOf('(')];
        static string IxCols(string s) => s[s.IndexOf('(')..];
    }

    /// <summary>표가 없으면 만들고, 레시피·팔레트 처음 값 넣기</summary>
    public void Init(MesOptions o, Func<DateTime> now)
    {
        using var c = Open();
        c.Execute("PRAGMA journal_mode=WAL;");   // 읽는 중에도 쓸 수 있게 (한 번만 설정하면 파일에 유지)
        foreach (var stmt in SchemaSql().Split(";\n", StringSplitOptions.RemoveEmptyEntries))
            if (!string.IsNullOrWhiteSpace(stmt)) c.Execute(stmt);
        Migrate(c);

        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM recipes") == 0)
        {
            const string sql = "INSERT INTO recipes(name,version,belt_speed_mm_s,ideal_cycle_s,params,note,created_at) VALUES(@n,1,@b,@c,@p,@note,@t)";
            c.Execute(sql, new { n = "STD", b = 50.0, c = o.Rules.IdealCycleS, t = now(),
                p = """{"inspect":{"min_defect_mm2":0.12,"open_px":7},"marking":"DOT","spc_n":3}""", note = "기본 레시피 (검사 기준 = dev inspection 기본값)" });
            c.Execute(sql, new { n = "SLOW", b = 30.0, c = 16.0, t = now(),
                p = """{"inspect":{"min_defect_mm2":0.12,"open_px":7},"marking":"DOT","spc_n":3}""", note = "시연·조명 조정용 저속" });
        }
        // 첫 실물 착수용 시험 레시피 32 mm/s (R1 통합 확인 협의 2026-11-20). 이미 있는 DB에도 없으면 한 번 넣음
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM recipes WHERE name='TEST32'") == 0)
            c.Execute("INSERT INTO recipes(name,version,belt_speed_mm_s,ideal_cycle_s,params,note,created_at) VALUES('TEST32',1,32.0,16.0,@p,@note,@t)",
                new { t = now(), p = """{"inspect":{"min_defect_mm2":0.12,"open_px":7},"marking":"DOT","spc_n":3}""", note = "첫 실물 착수 시험 (벨트 32 mm/s)" });
        var dockOf = o.Line.InitialPallets.ToDictionary(kv => kv.Value, kv => kv.Key);
        foreach (var code in o.Line.Pallets)
        {
            if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM pallets WHERE code=@code", new { code }) > 0) continue;
            var dock = dockOf.GetValueOrDefault(code);
            var status = o.Line.Kind(dock) == "LINE" ? "FILLING" : "SPARE";
            c.Execute("INSERT INTO pallets(code,dock,status,trips,updated_at) VALUES(@code,@dock,@status,0,@t)", new { code, dock, status, t = now() });
        }
    }

    /// <summary>예전 DB 파일에 새 칸 추가 (이미 있으면 건너뜀) — R1↔R6 운전 설계 반영분</summary>
    private void Migrate(DbConnection c)
    {
        const string dt = "TEXT", b = "INTEGER";
        (string Table, string Col, string Type)[] add =
        [
            ("discs", "run_id", "VARCHAR(40)"), ("discs", "slot_angle_ok", b), ("discs", "bin_estimated", $"{b} NOT NULL DEFAULT 0"),
            ("agv_tasks", "req_id", "VARCHAR(40)"), ("agv_tasks", "full_removed_at", dt),
            ("holds", "disc_no", "INT"), ("holds", "ack_result", "VARCHAR(30)"),
            ("holds", "release_cmd_id", "VARCHAR(16)"), ("holds", "release_ack", "VARCHAR(30)"),
            ("holds", "ack_reason", "VARCHAR(200)"), ("holds", "release_reason", "VARCHAR(200)"), ("holds", "release_requested_at", dt),
            // R1 역할 분담 v2 연동 협의안 (2026-11-18): 로트 예약·활성화, 원판 처리 건(cycleId)·레시피 버전·로트 귀속, 실물 재검
            ("lots", "reserved_at", dt), ("lots", "req_id", "VARCHAR(40)"), ("lots", "activate_cmd_id", "VARCHAR(40)"),
            ("discs", "cycle_id", "VARCHAR(40)"), ("discs", "recipe_version", "INT"), ("discs", "lot_check", "VARCHAR(20)"),
            ("holds", "separation", "VARCHAR(20)"), ("holds", "location", "VARCHAR(40)"), ("holds", "recovered_at", dt), ("holds", "recovered_by", "VARCHAR(30)"),
            // R1 도크 허가 협의안 (2026-11-19): 진입 전 R1 도크 사용 허가
            ("agv_tasks", "permit", "VARCHAR(12)"), ("agv_tasks", "permit_req", "VARCHAR(40)"), ("agv_tasks", "permit_at", dt),
            ("agv_tasks", "dispatch_pending", b), ("agv_tasks", "line_hold", "VARCHAR(12)"),
            ("agv_tasks", "release_req", "VARCHAR(40)"), ("agv_tasks", "release_at", dt),
            ("agv_tasks", "receipt_epoch", "VARCHAR(64)"),
            ("agv_tasks", "recovery_req", "VARCHAR(64)"),
            ("agv_tasks", "recovery_pos", "VARCHAR(8)"),
            // R1 통합 확인 협의 (2026-11-20): 마킹 결과 구분(OK·MISSING·OUTSIDE·UNKNOWN), AGV 빈 팔레트 배치 뒤 이탈 지연
            ("marks", "result", "VARCHAR(12)"), ("agv_tasks", "empty_placed_at", dt), ("agv_tasks", "exit_late", $"{b} NOT NULL DEFAULT 0"),
            ("alarms", "line_alarm_id", "TEXT"),
            // H-014-R6-1 (2026-12-03): 끝난 원판에 늦게 온 보고는 상태를 바꾸지 않고 '수신 이력'으로만 남김
            ("events", "note", "VARCHAR(40)"),
        ];
        foreach (var (t, col, type) in add)
        {
            try { c.Execute($"ALTER TABLE {t} ADD COLUMN {col} {type}"); }
            catch { continue; /* 이미 있음 */ }
            // 예전 기록의 run_id는 '원판 한 번 투입'(지금의 cycleId) 뜻 → 칸을 처음 만들 때 한 번만 옮겨 적음
            if (t == "discs" && col == "cycle_id") c.Execute("UPDATE discs SET cycle_id=run_id WHERE cycle_id IS NULL AND run_id IS NOT NULL");
        }
        foreach (var ix in new[] { "CREATE INDEX ix_disc_run ON discs(run_id)", "CREATE INDEX ix_agv_req ON agv_tasks(req_id)", "CREATE INDEX ix_disc_cycle ON discs(cycle_id)" })
            try { c.Execute(ix); } catch { /* 이미 있음 */ }
    }

    public string LastIdSql => "SELECT last_insert_rowid()";
}

/// <summary>한 번의 처리 = 연결 1개 + 트랜잭션 1개. 끝에서 Commit, 예외면 자동 Rollback.</summary>
public sealed class Tx : IDisposable
{
    private readonly Db _db;
    public DbConnection Conn { get; }
    public DbTransaction Tran { get; }
    private bool _done;

    public Tx(Db db, bool write)
    {
        _db = db;
        Conn = db.Open();
        Tran = ((SqliteConnection)Conn).BeginTransaction(deferred: !write);
    }

    public List<T> Q<T>(string sql, object? p = null) => Conn.Query<T>(sql, p, Tran).ToList();
    public T? One<T>(string sql, object? p = null) => Conn.QueryFirstOrDefault<T>(sql, p, Tran);
    public T? Scalar<T>(string sql, object? p = null) => Conn.ExecuteScalar<T>(sql, p, Tran);
    public int Exec(string sql, object? p = null) => Conn.Execute(sql, p, Tran);

    public long Insert(string sql, object? p = null)
    {
        Conn.Execute(sql, p, Tran);
        return Conn.ExecuteScalar<long>(_db.LastIdSql, transaction: Tran);
    }

    public void Commit() { Tran.Commit(); _done = true; }

    public void Dispose()
    {
        if (!_done) try { Tran.Rollback(); } catch { /* 연결이 이미 끊긴 경우 */ }
        Tran.Dispose();
        Conn.Dispose();
    }
}

// SQLite는 날짜를 글자로 저장 → 읽을 때 DateTime으로 변환
internal sealed class SqliteDateTimeHandler : SqlMapper.TypeHandler<DateTime>
{
    public override void SetValue(IDbDataParameter parameter, DateTime value) => parameter.Value = value;
    public override DateTime Parse(object value) => value is DateTime d ? d : DateTime.Parse((string)value);
}

internal sealed class SqliteNullableDateTimeHandler : SqlMapper.TypeHandler<DateTime?>
{
    public override void SetValue(IDbDataParameter parameter, DateTime? value) => parameter.Value = (object?)value ?? DBNull.Value;
    public override DateTime? Parse(object value) => value switch
    {
        null or DBNull => null,
        DateTime d => d,
        string s => DateTime.Parse(s),
        _ => Convert.ToDateTime(value),
    };
}
