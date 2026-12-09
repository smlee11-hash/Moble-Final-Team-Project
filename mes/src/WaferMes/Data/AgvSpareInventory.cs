namespace WaferMes.Data;

/// <summary>R1 상태 응답과 AGV 배차가 같은 기준으로 사용 가능한 예비 팔레트를 조회한다.</summary>
public static class AgvSpareInventory
{
    private const string Available = """
        FROM pallets p
        WHERE p.status='SPARE' AND p.dock IN @Docks
          AND NOT EXISTS (
            SELECT 1 FROM pallet_slots s WHERE s.pallet_id=p.id AND s.emptied_at IS NULL
          )
          AND NOT EXISTS (
            SELECT 1 FROM agv_tasks a
            WHERE (a.spare_pallet=p.code OR a.full_pallet=p.code)
              AND a.status IN ('QUEUED','WAIT_SPARE','SENT','ACKED','RUNNING')
          )
        """;

    public static int Count(Tx t, LineOptions line) =>
        t.Scalar<int>("SELECT COUNT(*) " + Available, new { Docks = line.SpareDocks.ToArray() });

    public static Pallet? Next(Tx t, LineOptions line, string? dock = null) =>
        t.One<Pallet>("SELECT p.* " + Available + " ORDER BY p.updated_at, p.id LIMIT 1",
            new { Docks = line.SpareDocks.Where(d => dock == null || d == dock).ToArray() });
}
