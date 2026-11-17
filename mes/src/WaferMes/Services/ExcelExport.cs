using System.Text.Json.Nodes;
using ClosedXML.Excel;
using WaferMes.Data;

namespace WaferMes.Services;

/// <summary>로트 엑셀 내보내기 (시트 6개: 요약 · 원판 · 다이 판정 · 마킹 · 알람 · 이벤트)</summary>
public static class ExcelExport
{
    private static readonly XLColor Head = XLColor.FromHtml("#1F3A5F");
    private static readonly XLColor OkF = XLColor.FromHtml("#E6F4EA"), NgF = XLColor.FromHtml("#FDE7E7"), UnF = XLColor.FromHtml("#FFF4D6");

    private static IXLWorksheet Sheet(XLWorkbook wb, string title, string[] header, List<object?[]> rows)
    {
        var ws = wb.Worksheets.Add(title);
        for (var c = 0; c < header.Length; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.Value = header[c];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = Head;
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }
        for (var r = 0; r < rows.Count; r++)
            for (var c = 0; c < rows[r].Length; c++)
            {
                var v = rows[r][c];
                var cell = ws.Cell(r + 2, c + 1);
                switch (v)
                {
                    case null: break;
                    case DateTime d: cell.Value = d; cell.Style.DateFormat.Format = "yyyy-mm-dd hh:mm:ss"; break;
                    case int i: cell.Value = i; break;
                    case long l: cell.Value = l; break;
                    case double x: cell.Value = x; break;
                    case bool b: cell.Value = b ? "Y" : ""; break;
                    default: cell.Value = v.ToString(); break;
                }
            }
        ws.SheetView.FreezeRows(1);
        if (rows.Count > 0) ws.Range(1, 1, rows.Count + 1, header.Length).SetAutoFilter();
        ws.Columns(1, header.Length).AdjustToContents(1, Math.Min(rows.Count + 1, 300), 8, 50);
        return ws;
    }

    public static byte[] LotWorkbook(Tx t, Lot lot, Dictionary<string, object?> kpi)
    {
        using var wb = new XLWorkbook();
        var k = JsonNode.Parse(Json.Ser(kpi))!.AsObject();
        var c = k["counts"] as JsonObject ?? [];
        var o = k["oee"] as JsonObject ?? [];
        var a = k["alarms"] as JsonObject ?? [];
        string Pct(JsonObject j, string key) => j.Dbl(key) is { } v ? $"{v * 100:0.0}%" : "-";

        var sum = wb.Worksheets.Add("요약");
        var lines = new (string, object?)[]
        {
            ("로트", lot.LotNo), ("레시피", (k["lot"] as JsonObject)?.Str("recipe")), ("상태", lot.Status),
            ("시작", lot.StartedAt), ("종료", lot.EndedAt), ("작업자", lot.Operator ?? "-"), ("", null),
            ("투입(출구 IR)", c.Int("fed")), ("검사", c.Int("inspected")), ("OK", c.Int("ok")), ("NG", c.Int("ng")),
            ("UNKNOWN", c.Int("unknown")), ("수율", Pct(k, "yield")), ("팔레트 적재", c.Int("placed")), ("수거함", c.Int("in_bin")),
            ("반출", c.Int("shipped")), ("", null), ("UPH(장/시간)", k.Dbl("uph")), ("평균 리드타임(s)", k.Dbl("lead_time_s")),
            ("평균 택트(s)", k.Dbl("takt_s")), ("", null), ("OEE", Pct(o, "oee")), ("가용률", Pct(o, "availability")),
            ("성능", Pct(o, "performance")), ("품질", Pct(o, "quality")), ("OEE 기준", o.Str("basis")), ("", null),
            ("■알람 횟수", a.Int("stops")), ("정지 시간(s)", a.Dbl("downtime_s")), ("MTTR(s)", a.Dbl("mttr_s")),
            ("마킹 점 다이 안 비율", Pct(k["marking"] as JsonObject ?? [], "inside_rate")),
        };
        sum.Cell(1, 1).Value = "항목"; sum.Cell(1, 2).Value = "값";
        sum.Range(1, 1, 1, 2).Style.Font.SetBold().Font.SetFontColor(XLColor.White).Fill.SetBackgroundColor(Head);
        for (var i = 0; i < lines.Length; i++)
        {
            sum.Cell(i + 2, 1).Value = lines[i].Item1;
            var v = lines[i].Item2;
            var cell = sum.Cell(i + 2, 2);
            if (v is DateTime d) { cell.Value = d; cell.Style.DateFormat.Format = "yyyy-mm-dd hh:mm:ss"; }
            else if (v is int n) cell.Value = n;
            else if (v is double x) cell.Value = x;
            else if (v != null) cell.Value = v.ToString();
        }
        sum.Column(1).Width = 24; sum.Column(2).Width = 28;

        var discs = t.Q<Disc>("SELECT * FROM discs WHERE lot_id=@Id ORDER BY inspected_at, id", lot);
        var ids = discs.Select(d => d.Id).ToList();
        var map = discs.ToDictionary(d => d.Id);
        var dieRows = ids.Count > 0 ? t.Q<DieResult>("SELECT * FROM die_results WHERE disc_id IN @ids ORDER BY disc_id, die", new { ids }) : [];
        var ngOf = dieRows.Where(r => r.Status == "NG").GroupBy(r => r.DiscId).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(r => $"{r.Die}:{r.DefectType}")));

        var ws = Sheet(wb, "원판", ["원판", "통과", "판정", "UNKNOWN 이유", "불량 다이", "최종 위치", "팔레트", "칸", "각도(°)", "노치 오차(°)", "보류", "검사 시각", "완료 시각", "리드타임(s)"],
            discs.Select(d => new object?[]
            {
                d.DiscNo, d.PassNo, d.Result, d.UnknownReason, ngOf.GetValueOrDefault(d.Id), DiscState.LabelOf(d.State), d.PalletCode, d.SlotNo,
                d.AngleDeg, d.NotchErrDeg, d.OnHold, d.InspectedAt, d.FinishedAt,
                d.FinishedAt.HasValue ? Math.Round((d.FinishedAt.Value - d.InspectedAt).TotalSeconds, 1) : null,
            }).ToList());
        for (var r = 0; r < discs.Count; r++)
            ws.Cell(r + 2, 3).Style.Fill.BackgroundColor = discs[r].Result switch { "OK" => OkF, "NG" => NgF, _ => UnF };

        Sheet(wb, "다이 판정", ["원판", "통과", "다이", "판정", "불량 종류", "X(mm)", "Y(mm)", "넓이(mm²)"],
            dieRows.Select(x => new object?[] { map[x.DiscId].DiscNo, map[x.DiscId].PassNo, x.Die, x.Status, x.DefectType, x.XMm, x.YMm, x.AreaMm2 }).ToList());

        var marks = ids.Count > 0 ? t.Q<Mark>("SELECT * FROM marks WHERE disc_id IN @ids ORDER BY id", new { ids }) : [];
        Sheet(wb, "마킹", ["원판", "다이", "X(mm)", "Y(mm)", "다이 안/밖", "오차(mm)", "생략", "시각"],
            marks.Select(m => new object?[] { map[m.DiscId].DiscNo, m.Die, m.XMm, m.YMm, m.Inside switch { true => "안", false => "밖", _ => "-" }, m.ErrMm, m.Skipped ? "생략" : "", m.MarkedAt }).ToList());

        var alarms = t.Q<Alarm>("SELECT * FROM alarms WHERE (lot_id=@id OR raised_at >= @t0) AND raised_at <= @t1 ORDER BY raised_at",
            new { id = lot.Id, t0 = lot.StartedAt, t1 = lot.EndedAt ?? DateTime.Now.AddYears(1) });
        Sheet(wb, "알람", ["발생", "수준", "코드", "이름", "출처", "설비", "원판", "내용", "확인", "확인자", "해제", "지속(s)"],
            alarms.Select(x => new object?[]
            {
                x.RaisedAt, x.Level, x.Code, Names.AlarmName(x.Code), x.Source, x.Equip, x.DiscNo, x.Message, x.AckedAt, x.AckedBy, x.ClearedAt,
                x.ClearedAt.HasValue ? Math.Round((x.ClearedAt.Value - x.RaisedAt).TotalSeconds, 1) : null,
            }).ToList());

        var evs = t.Q<EventRow>("SELECT * FROM events WHERE lot_id=@Id ORDER BY id LIMIT 20000", lot);
        Sheet(wb, "이벤트", ["시각", "토픽", "설비", "이름", "원판", "내용"],
            evs.Select(e => new object?[] { e.Ts, e.Topic, e.Equip, e.Name, e.DiscNo, e.Payload is { Length: > 300 } p ? p[..300] : e.Payload }).ToList());

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }
}
