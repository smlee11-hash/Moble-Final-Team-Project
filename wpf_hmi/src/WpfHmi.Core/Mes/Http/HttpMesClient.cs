using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WpfHmi.Core.Options;

namespace WpfHmi.Core.Mes.Http;

/// <summary>
/// 진짜 MES(R6, ASP.NET) REST로 지난 기록을 조회 (Mes:Mode=http). 근거: mes/docs/REST_API.md, mes/src/WaferMes/Api.cs.
/// - 응답 → 화면 모델 변환은 MesMapper 한 곳
/// - 실패(꺼짐·시간 초과·오류 응답·깨진 JSON)는 MesUnavailableException 하나로 → 화면은 마지막 값 + "오래됨"
/// - Start() 뒤 Mes:PollSec마다 /api/health → 위쪽 띠 MES ●○, 받은 메시지 수가 늘면 Changed
/// - 8-1: 원판·알람, 8-2: ⑤ KPI(로트별), 8-3: ⑥ 레시피 (GET·POST /api/recipes)
/// </summary>
public sealed class HttpMesClient : IMesClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly MesOptions _o;
    private readonly ILogger _log;
    private readonly Func<DateTime> _clock;
    private readonly Dictionary<long, (string LotNo, string Recipe)> _lots = [];
    private List<RecipeInfo> _recipes = [];
    private readonly object _gate = new();
    private CancellationTokenSource? _poll;
    private long? _received;
    private bool _failLogged;

    /// <param name="handler">테스트용 (없으면 실제 네트워크).</param>
    public HttpMesClient(IOptions<MesOptions> options, MesStatus status, ILogger<HttpMesClient>? logger = null,
        HttpMessageHandler? handler = null, Func<DateTime>? clock = null)
    {
        _o = options.Value;
        Status = status;
        _log = logger ?? NullLogger<HttpMesClient>.Instance;
        _clock = clock ?? (() => DateTime.Now);
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri(_o.BaseUrl.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(0.5, _o.TimeoutSec));
    }

    public MesStatus Status { get; }
    public string DiscTimeLabel => "검사 시각";
    public event Action? Changed;

    // ===================== 원판 =====================

    public async Task<IReadOnlyList<DiscRecord>> GetDiscsAsync(DiscQuery query)
    {
        // 로트 키 = MES 로트 id (/api/lots의 id, Api.cs /api/discs?lot=)
        var no = (query.No is int n ? $"&no={n}" : "") + (long.TryParse(query.Lot, out var lot) ? $"&lot={lot}" : "");
        List<MesDisc> rows;
        if (query.OnlyNg)
        {
            // MES result= 거르기는 값 하나 → NG와 판정 불가를 따로 받아 합침 (화면의 "NG만" = NG + 판정 불가)
            var ng = await GetAsync<List<MesDisc>>($"api/discs?result=NG&limit=200{no}");
            var unk = await GetAsync<List<MesDisc>>($"api/discs?result=UNKNOWN&limit=200{no}");
            rows = ng.Concat(unk).OrderByDescending(d => d.Id).ToList();
        }
        else rows = await GetAsync<List<MesDisc>>($"api/discs?limit=200{no}");

        await EnsureLotsAsync(rows.Select(r => r.LotId));
        lock (_gate)
            return rows.Select(r => MesMapper.Disc(r, r.LotId is long id && _lots.TryGetValue(id, out var l) ? l : null)).ToList();
    }

    public async Task<DiscRecord?> GetDiscAsync(int no, string? key = null)
    {
        var url = $"api/discs/{no}" + DetailQuery(key);
        var detail = await GetAsync<MesDiscDetail>(url, allowNotFound: true);
        if (detail is not { Ok: true, Disc: { } d }) return null;
        // MES는 없는 pass_id면 404 대신 최신 건을 돌려줌 (Api.cs 129행) → 다른 건을 보여 주지 않게 id가 다르면 못 찾음으로
        if (PassId(key) is long want && d.Id != want) return null;
        await EnsureLotsAsync([d.LotId]);
        lock (_gate)
            return MesMapper.Disc(d, d.LotId is long id && _lots.TryGetValue(id, out var l) ? l : null, detail);
    }

    /// <summary>
    /// 상세 조회 질의: 키 없음 = 최신 처리 건, "id-{n}" = ?pass_id=n (cycle·run id가 없는 옛 기록),
    /// 그 밖 = ?cycleId= (MES는 cycleId 값이 예전 run_id와 같아도 찾아 줌). 값은 URL 인코딩.
    /// </summary>
    public static string DetailQuery(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        if (PassId(key) is long passId) return $"?pass_id={passId}";   // MES Api.cs /api/discs/{no}?pass_id= (예전 방식, 지원함)
        return $"?cycleId={Uri.EscapeDataString(key)}";
    }

    private static long? PassId(string? key)
        => key is not null && key.StartsWith("id-", StringComparison.Ordinal) && long.TryParse(key[3..], out var id) ? id : null;

    /// <summary>로트 번호·레시피는 원판 목록에 없음 → /api/lots로 채워 둠 (모르는 로트가 나올 때만 다시 읽음).</summary>
    private async Task EnsureLotsAsync(IEnumerable<long?> ids)
    {
        bool missing;
        lock (_gate) missing = ids.Any(i => i is long id && !_lots.ContainsKey(id));
        if (!missing) return;
        var lots = await GetAsync<List<MesLot>>("api/lots");
        lock (_gate)
            foreach (var l in lots) _lots[l.Id] = MesMapper.Lot(l);
    }

    // ===================== 알람 =====================

    public async Task<IReadOnlyList<AlarmHistoryRow>> GetAlarmsAsync(DateTime from)
    {
        // MES는 기간 거르기가 없음 (limit만, 최신순) → 받아서 거름
        var rows = await GetAsync<List<MesAlarm>>("api/alarms?limit=500");
        return rows.Select(MesMapper.Alarm).Where(a => a.RaisedAt >= from).OrderByDescending(a => a.RaisedAt).ToList();
    }

    // ===================== ⑤ 통계 (8-2) =====================

    public async Task<IReadOnlyList<LotSummary>> GetLotsAsync()
    {
        var lots = await GetAsync<List<MesLot>>("api/lots");
        lock (_gate)
            foreach (var l in lots) _lots[l.Id] = MesMapper.Lot(l);
        return lots.Select(MesMapper.LotSummary).ToList();
    }

    /// <summary>/api/kpi(계산은 MES) + /api/holds(SPC 보류) + /api/lots(끝난 시각·레시피).</summary>
    public async Task<KpiReport> GetKpiAsync(string? lotKey = null)
    {
        var kpi = await GetAsync<MesKpi>(lotKey is { Length: > 0 } ? $"api/kpi?lot={Uri.EscapeDataString(lotKey)}" : "api/kpi");
        if (kpi.Lot is null) return MesMapper.Kpi(kpi, [], null);
        var holds = await GetAsync<List<MesHold>>("api/holds");
        var lot = (await GetLotsAsync()).FirstOrDefault(l => l.Key == kpi.Lot.Id.ToString());
        return MesMapper.Kpi(kpi, holds, lot);
    }

    /// <summary>① 운전 화면 KPI: /api/kpi (진행 중 로트) 한 번만 — 보류·로트 목록은 안 부름.</summary>
    public async Task<LiveKpi> GetLiveKpiAsync() => MesMapper.LiveKpi(await GetAsync<MesKpi>("api/kpi"));

    // ===================== ⑥ 레시피 (8-3) =====================

    /// <summary>칸 = RecipeFormat (MES 행 형식). 마킹 방식 선택지는 지금 MES 레시피에 있는 값.</summary>
    public async Task<IReadOnlyList<RecipeField>> GetRecipeFieldsAsync()
        => RecipeFormat.Fields(MesRecipeMapper.Markings(await GetRecipesAsync()));

    /// <summary>GET /api/recipes (이름 순, 새 버전이 위). 저장 때 params 원문을 쓰려고 마지막 목록을 보관.</summary>
    public async Task<IReadOnlyList<RecipeInfo>> GetRecipesAsync()
    {
        var rows = await GetAsync<List<MesRecipe>>("api/recipes");
        var list = rows.Select(MesRecipeMapper.Recipe).ToList();
        lock (_gate) _recipes = list;
        return list;
    }

    /// <summary>
    /// POST /api/recipes → 같은 이름의 새 버전 (MES가 버전 +1). baseVersion(고친 버전)의 params 전체에서 아는 칸만 바꿔 보냄 → 모르는 키 보존.
    /// 범위 밖 값은 보내지 않고 거부. MES 거부(400 등)는 사유를 담아 실패 (MES 연결은 그대로), 응답 없음은 MES 끊김.
    /// 저장 뒤 목록을 다시 읽어 저장된 버전을 돌려줌. MES엔 작성자 칸이 없어 메모 뒤에 붙임.
    /// </summary>
    public async Task<RecipeInfo> SaveRecipeAsync(string name, IReadOnlyDictionary<string, string> values, string author, string note,
        int? baseVersion = null)
    {
        List<RecipeInfo> known;
        lock (_gate) known = _recipes;
        if (!known.Any(r => r.Name == name)) known = [.. await GetRecipesAsync()];
        var fields = RecipeFormat.Fields(MesRecipeMapper.Markings(known));
        var errors = fields.Select(f => f.Check(values.GetValueOrDefault(f.Key))).OfType<string>().ToList();
        if (errors.Count > 0)
            throw new MesUnavailableException($"저장 안 함 (MES에 보내지 않음): {string.Join(", ", errors)}", notYet: true);

        var basis = known.Where(r => r.Name == name).OrderByDescending(r => r.Version)
            .FirstOrDefault(r => baseVersion is null || r.Version == baseVersion);
        var memo = author is "" or "-" ? note : string.IsNullOrWhiteSpace(note) ? $"작성 {author}" : $"{note} · 작성 {author}";
        var body = MesRecipeMapper.SaveBody(name, values, fields, basis?.ParamsJson, memo);

        MesSaveResult result;
        try
        {
            using var content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            using var res = await _http.PostAsync("api/recipes", content);
            result = await ReadSaveAsync(res);
            Ok();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status.ReportFail();
            var why = ex is TaskCanceledException ? $"{_o.TimeoutSec:0.#} s 안에 응답 없음" : ex.Message;
            _log.LogWarning("MES 레시피 저장 실패 {Name}: {Why}", name, why);
            throw new MesUnavailableException($"MES 저장 실패: {why}", ex);
        }
        if (!result.Ok)
        {
            _log.LogWarning("MES가 레시피 저장 거부 {Name}: {Msg}", name, result.Msg);
            throw new MesUnavailableException($"MES가 저장을 거부함: {result.Msg ?? "사유 없음"}", notYet: true);
        }
        _log.LogInformation("레시피 저장 {Name} v{Version}", name, result.Version);
        var after = await GetRecipesAsync();
        return after.FirstOrDefault(r => r.Name == name && r.Version == result.Version)
            ?? after.Where(r => r.Name == name).OrderByDescending(r => r.Version).First();
    }

    /// <summary>POST 응답 읽기: 성공 {ok,id,version} / 거부 {ok:false,msg} (400 등). 본문이 깨졌으면 상태 코드로.</summary>
    private static async Task<MesSaveResult> ReadSaveAsync(HttpResponseMessage res)
    {
        MesSaveResult? r = null;
        try { r = await res.Content.ReadFromJsonAsync<MesSaveResult>(MesMapper.Json); }
        catch (JsonException) { }
        catch (NotSupportedException) { }
        if (res.IsSuccessStatusCode) return r is { Ok: true } ? r : new MesSaveResult(false, Msg: r?.Msg ?? "응답에 ok 없음");
        return new MesSaveResult(false, Msg: r?.Msg ?? $"MES 응답 {(int)res.StatusCode}");
    }

    // ===================== 상태 (MES ●○, 새 기록) =====================

    /// <summary>Mes:PollSec마다 상태 확인을 시작 (앱 시작 때 한 번).</summary>
    public void Start()
    {
        if (_poll is not null) return;
        _poll = new CancellationTokenSource();
        var token = _poll.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                await PollHealthAsync();
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _o.PollSec)), token); }
                catch (OperationCanceledException) { break; }
            }
        });
    }

    /// <summary>/api/health 한 번. 받은 메시지 수가 늘었으면 Changed (처음 한 번은 비교만).</summary>
    public async Task PollHealthAsync()
    {
        try
        {
            var h = await GetAsync<MesHealth>("api/health");
            Status.Warning = !h.Mqtt ? "MES가 MQTT 브로커에 못 붙음" : !h.Db ? "MES DB 오류" : "";
            long? before;
            lock (_gate) { before = _received; _received = h.Received; }
            if (before is long b && h.Received != b) Changed?.Invoke();
        }
        catch (MesUnavailableException) { /* 상태는 GetAsync가 이미 바꿈 */ }
    }

    // ===================== 공통 =====================

    private async Task<T> GetAsync<T>(string url, bool allowNotFound = false)
    {
        try
        {
            using var res = await _http.GetAsync(url);
            if (allowNotFound && res.StatusCode == HttpStatusCode.NotFound)
            {
                Ok();
                return default!;
            }
            if (!res.IsSuccessStatusCode)
                throw new HttpRequestException($"MES 응답 {(int)res.StatusCode}");
            var body = await res.Content.ReadFromJsonAsync<T>(MesMapper.Json) ?? throw new JsonException("빈 응답");
            Ok();
            return body;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            Status.ReportFail();
            var why = ex is TaskCanceledException ? $"{_o.TimeoutSec:0.#} s 안에 응답 없음" : ex.Message;
            if (!_failLogged)
            {
                _failLogged = true;
                _log.LogWarning("MES 조회 실패 {Base}{Url}: {Why} — 화면은 마지막 값 유지", _http.BaseAddress, url, why);
            }
            else _log.LogDebug("MES 조회 실패 {Url}: {Why}", url, why);
            throw new MesUnavailableException($"MES 조회 실패: {why}", ex);
        }
    }

    private void Ok()
    {
        if (_failLogged) _log.LogInformation("MES 다시 연결됨 {Base}", _http.BaseAddress);
        _failLogged = false;
        Status.ReportOk(_clock());
    }

    public void Dispose()
    {
        _poll?.Cancel();
        _http.Dispose();
    }
}
