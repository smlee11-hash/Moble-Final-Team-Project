using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using WaferMes.Data;
using WaferMes.Services;

namespace WaferMes.Tests;

public sealed class MesRecoveryTests : IDisposable
{
    private sealed class Capture : IMqttOut
    {
        public List<(string Topic, JsonObject Message, bool Retained)> Sent { get; } = [];

        public void Publish(string topic, object payload, bool retain = false, Func<bool>? isCurrent = null) =>
            Sent.Add((topic, JsonNode.Parse(payload as string ?? Json.Ser(payload))!.AsObject(), retain));

        public JsonObject RetainedLot()
        {
            var publication = Sent.Last(message => message.Topic == Topics.MesLot);
            Assert.True(publication.Retained);
            return publication.Message;
        }

        public List<JsonObject> EventReplies() =>
            Sent.Where(message => message.Topic == Topics.MesLineEventResult)
                .Select(message => message.Message).ToList();
    }

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"mes_recovery_{Guid.NewGuid():N}.db");
    private readonly MesOptions _options;
    private readonly Db _db;
    private DateTime _now = new(2026, 11, 25, 10, 0, 0);

    public MesRecoveryTests()
    {
        _options = new MesOptions { Database = new DatabaseOptions { SqliteFile = _file } };
        _db = new Db(_options.Database);
        _db.Init(_options, () => _now);
    }

    public void Dispose()
    {
        using (var connection = (SqliteConnection)_db.Open())
            SqliteConnection.ClearPool(connection);
        foreach (var path in new[] { _file, _file + "-wal", _file + "-shm" })
            File.Delete(path);
    }

    private MesService OpenMes(Capture capture) => new(_options, new Db(_options.Database), capture, new LiveHub(), () => _now);

    [Fact]
    public async Task Activation_replay_after_restart_keeps_the_active_recipe_and_lot_history()
    {
        var first = new Capture();
        var mes = OpenMes(first);
        await mes.FlushAsync();
        Assert.True(first.RetainedLot().ContainsKey("lot_no"));
        Assert.Null(first.RetainedLot()["lot_no"]);
        Assert.Null(first.RetainedLot()["next_lot"]);

        await mes.StartLotAsync(1, 10, "test", "reserve-first");
        var pending = first.RetainedLot()["next_lot"]!.AsObject();
        Assert.Null(first.RetainedLot()["lot_no"]);
        var original = pending.Str("lot_no");
        await mes.HandleAsync(Topics.LineMesLotActivate, JsonSerializer.Serialize(new
        {
            cmd = "ACTIVATE_LOT", cmdId = "activate-first", lotNo = original, recipeId = 1, recipeVersion = 1,
        }));

        await mes.StartLotAsync(2, 20, "test", "reserve-second");
        var beforeSwitch = first.RetainedLot();
        Assert.Equal(original, beforeSwitch.Str("lot_no"));
        var waiting = beforeSwitch["next_lot"]!.AsObject();
        var target = waiting.Str("lot_no");
        var frozenRecipe = waiting["recipe"]!.DeepClone();
        var request = new { cmd = "ACTIVATE_LOT", cmdId = "activate-second", lotNo = target, recipeId = 2, recipeVersion = 1 };

        await mes.HandleAsync(Topics.LineMesLotActivate, JsonSerializer.Serialize(request with { cmdId = "activate-rejected", recipeVersion = 9 }));
        var rejection = first.Sent.Last(message => message.Topic == Topics.MesLineLotActivateResult).Message;
        Assert.Equal(("activate-rejected", "ERR", "RECIPE_VERSION_MISMATCH"),
            (rejection.Str("cmdId"), rejection.Str("status"), rejection.Str("reason")));
        Assert.Equal(original, first.RetainedLot().Str("lot_no"));

        _now = _now.AddSeconds(5);
        await mes.HandleAsync(Topics.LineMesLotActivate, JsonSerializer.Serialize(request));  // R1에서 첫 DONE 유실
        await mes.HandleAsync(Topics.LineMesLotActivate, JsonSerializer.Serialize(request));
        var repeated = first.Sent.Last(message => message.Topic == Topics.MesLineLotActivateResult).Message;
        Assert.Equal(("DONE", true), (repeated.Str("status"), repeated.Bool("again")));

        using (var t = _db.BeginWrite())
        {
            t.Exec("UPDATE recipes SET version=2, belt_speed_mm_s=60, params='{}' WHERE id=2");
            t.Commit();
        }
        _now = _now.AddMinutes(1);
        var afterRestart = new Capture();
        mes = OpenMes(afterRestart);
        mes.MarkAllDirty();
        await mes.FlushAsync();

        var active = afterRestart.RetainedLot();
        Assert.Equal(target, active.Str("lot_no"));
        Assert.True(JsonNode.DeepEquals(frozenRecipe, active["recipe"]));
        Assert.Null(active["next_lot"]);
        await mes.HandleAsync(Topics.LineMesLotActivate, JsonSerializer.Serialize(request));
        var reply = Assert.Single(afterRestart.Sent, message => message.Topic == Topics.MesLineLotActivateResult);
        Assert.False(reply.Retained);
        Assert.Equal(("activate-second", "DONE", target, 2, 1, true),
            (reply.Message.Str("cmdId"), reply.Message.Str("status"), reply.Message.Str("lotNo"),
             reply.Message.Int("recipeId"), reply.Message.Int("recipeVersion"), reply.Message.Bool("again")));

        using var stored = _db.Begin();
        var lots = stored.Q<Lot>("SELECT * FROM lots ORDER BY id");
        Assert.Collection(lots,
            old => Assert.Equal((original, "DONE", _now.AddMinutes(-1)), (old.LotNo, old.Status, old.EndedAt)),
            current => Assert.Equal((target, "RUN", "activate-second", _now.AddMinutes(-1)),
                (current.LotNo, current.Status, current.ActivateCmdId, current.StartedAt)));
    }

    [Fact]
    public async Task Storage_failure_rolls_back_and_replay_of_fifty_events_is_idempotent()
    {
        var original = new Capture();
        var mes = OpenMes(original);
        var batch = Enumerable.Range(1, 50).Select(n => new
        {
            @event = "INSPECTED", eventId = $"recover-{n}", cycleId = $"cycle-{n}", discNo = n,
            source = "r1", result = "OK",
        }).ToArray();

        using (var t = _db.BeginWrite())
        {
            t.Exec("""
                CREATE TRIGGER test_inspection_write_failure BEFORE INSERT ON discs
                BEGIN
                    SELECT RAISE(ABORT, 'test storage failure');
                END;
                """);
            t.Commit();
        }
        await mes.HandleAsync(Topics.LineMesEvent, JsonSerializer.Serialize(batch[0]));
        var failed = Assert.Single(original.EventReplies());
        Assert.Equal(("EVENT_FAILED", batch[0].eventId), (failed.Str("type"), failed.Str("eventId")));
        using (var t = _db.BeginWrite())
        {
            Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM events WHERE topic=@topic", new { topic = Topics.LineMesEvent }));
            Assert.Equal(0, t.Scalar<long>("SELECT COUNT(*) FROM discs"));
            t.Exec("DROP TRIGGER test_inspection_write_failure");
            t.Commit();
        }

        original.Sent.Clear();
        foreach (var evt in batch)
            await mes.HandleAsync(Topics.LineMesEvent, JsonSerializer.Serialize(evt));
        Assert.Equal(batch.Select(evt => evt.eventId), original.EventReplies().Select(reply => reply.Str("eventId")));
        Assert.All(original.EventReplies(), reply =>
            Assert.Equal(("EVENT_SAVED", false), (reply.Str("type"), reply.Bool("duplicate"))));

        var recovered = new Capture();
        mes = OpenMes(recovered);
        foreach (var evt in batch)
            await mes.HandleAsync(Topics.LineMesEvent, JsonSerializer.Serialize(evt));  // 저장 응답을 못 받은 R1 재전송
        var retries = recovered.EventReplies();
        Assert.Equal(batch.Select(evt => evt.eventId), retries.Select(reply => reply.Str("eventId")));
        Assert.All(retries, reply => Assert.Equal(("EVENT_SAVED", true), (reply.Str("type"), reply.Bool("duplicate"))));

        await mes.HandleAsync(Topics.LineMesEvent, JsonSerializer.Serialize(batch[0] with { result = "NG" }));
        Assert.Equal("EVENT_CONFLICT", recovered.EventReplies()[^1].Str("type"));
        using var stored = _db.Begin();
        Assert.Equal(50, stored.Scalar<long>("SELECT COUNT(*) FROM events WHERE topic=@topic", new { topic = Topics.LineMesEvent }));
        Assert.Equal(50, stored.Scalar<long>("SELECT COUNT(*) FROM discs"));
        Assert.Equal("OK", stored.Scalar<string>("SELECT result FROM discs WHERE cycle_id='cycle-1'"));
    }
}
