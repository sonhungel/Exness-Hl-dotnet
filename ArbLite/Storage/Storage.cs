using ArbLite.Config;
using ArbLite.Models;
using Microsoft.Data.Sqlite;
using Serilog;
using System.Collections.Concurrent;
using System.Text.Json;

namespace ArbLite.Storage;

public sealed class ArbStorage : IDisposable
{
    private readonly StorageConfig _cfg;
    private readonly SqliteConnection _conn;
    private readonly ConcurrentQueue<PriceTick> _tickBuffer  = new();
    private readonly ConcurrentQueue<ArbSignal> _signalBuffer = new();

    public ArbStorage(AppConfig cfg)
    {
        _cfg  = cfg.Storage;
        _conn = new SqliteConnection($"Data Source={_cfg.DbPath}");
        _conn.Open();
        InitDb();
    }

    private void InitDb()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
        cmd.ExecuteNonQuery();

        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS signals (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp    INTEGER NOT NULL,
    symbol       TEXT    NOT NULL,
    score        REAL,
    tier         TEXT,
    basis_pct    REAL,
    z_score      REAL,
    funding_apr  REAL,
    align_bonus  REAL,
    epoch_decay  REAL,
    action       TEXT,
    components   TEXT
);
CREATE TABLE IF NOT EXISTS ticks (
    id        INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp INTEGER NOT NULL,
    symbol    TEXT    NOT NULL,
    source    TEXT,
    mid       REAL
);
CREATE INDEX IF NOT EXISTS idx_signals_ts ON signals(timestamp);
CREATE INDEX IF NOT EXISTS idx_ticks_ts   ON ticks(timestamp);";
        cmd.ExecuteNonQuery();
        Log.Information("[Storage] Database khởi tạo: {Path}", _cfg.DbPath);
    }

    public void EnqueueTick(PriceTick tick)   => _tickBuffer.Enqueue(tick);
    public void EnqueueSignal(ArbSignal sig)  => _signalBuffer.Enqueue(sig);

    public async Task RunSnapshotAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_cfg.SnapshotIntervalMs));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { FlushBuffers(); }
            catch (Exception ex) { Log.Error(ex, "[Storage] Lỗi flush buffer"); }
        }
    }

    public List<ArbSignal> GetRecentSignals(int limit = 50)
    {
        var results = new List<ArbSignal>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
SELECT timestamp,symbol,score,tier,basis_pct,z_score,funding_apr,align_bonus,epoch_decay,action,components
FROM signals ORDER BY timestamp DESC LIMIT @limit";
        cmd.Parameters.AddWithValue("@limit", limit);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var comp = JsonSerializer.Deserialize<Dictionary<string, double>>(reader.GetString(10)) ?? new();
            results.Add(new ArbSignal(
                reader.GetString(1),
                reader.GetDouble(2),
                reader.GetString(3),
                reader.GetDouble(4),
                reader.GetDouble(5),
                reader.GetDouble(6),
                reader.GetDouble(7),
                reader.GetDouble(8),
                reader.GetString(9),
                comp,
                reader.GetInt64(0)));
        }
        return results;
    }

    private void FlushBuffers()
    {
        using var tx = _conn.BeginTransaction();
        try
        {
            int ticks = FlushTicks(tx);
            int sigs  = FlushSignals(tx);
            tx.Commit();
            if (ticks > 0 || sigs > 0)
                Log.Information("[Storage] Flush {Ticks} ticks, {Sigs} signals", ticks, sigs);
        }
        catch { tx.Rollback(); throw; }
    }

    private int FlushTicks(SqliteTransaction tx)
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO ticks (timestamp,symbol,source,mid) VALUES (@ts,@sym,@src,@mid)";
        var pTs  = cmd.Parameters.Add("@ts",  SqliteType.Integer);
        var pSym = cmd.Parameters.Add("@sym", SqliteType.Text);
        var pSrc = cmd.Parameters.Add("@src", SqliteType.Text);
        var pMid = cmd.Parameters.Add("@mid", SqliteType.Real);

        while (_tickBuffer.TryDequeue(out var tick))
        {
            pTs.Value  = tick.ReceivedAt;
            pSym.Value = tick.Symbol;
            pSrc.Value = tick.Source;
            pMid.Value = tick.Mid;
            cmd.ExecuteNonQuery();
            count++;
        }
        return count;
    }

    private int FlushSignals(SqliteTransaction tx)
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT INTO signals
    (timestamp,symbol,score,tier,basis_pct,z_score,funding_apr,align_bonus,epoch_decay,action,components)
VALUES (@ts,@sym,@score,@tier,@basis,@z,@fapr,@align,@epoch,@action,@comp)";
        var sTs    = cmd.Parameters.Add("@ts",     SqliteType.Integer);
        var sSym   = cmd.Parameters.Add("@sym",    SqliteType.Text);
        var sScore = cmd.Parameters.Add("@score",  SqliteType.Real);
        var sTier  = cmd.Parameters.Add("@tier",   SqliteType.Text);
        var sBasis = cmd.Parameters.Add("@basis",  SqliteType.Real);
        var sZ     = cmd.Parameters.Add("@z",      SqliteType.Real);
        var sFapr  = cmd.Parameters.Add("@fapr",   SqliteType.Real);
        var sAlign = cmd.Parameters.Add("@align",  SqliteType.Real);
        var sEpoch = cmd.Parameters.Add("@epoch",  SqliteType.Real);
        var sAct   = cmd.Parameters.Add("@action", SqliteType.Text);
        var sComp  = cmd.Parameters.Add("@comp",   SqliteType.Text);

        while (_signalBuffer.TryDequeue(out var sig))
        {
            sTs.Value    = sig.Timestamp;
            sSym.Value   = sig.Symbol;
            sScore.Value = sig.Score;
            sTier.Value  = sig.Tier;
            sBasis.Value = sig.BasisPct;
            sZ.Value     = sig.ZScore;
            sFapr.Value  = sig.FundingApr;
            sAlign.Value = sig.AlignBonus;
            sEpoch.Value = sig.EpochDecay;
            sAct.Value   = sig.Action;
            sComp.Value  = JsonSerializer.Serialize(sig.Components);
            cmd.ExecuteNonQuery();
            count++;
        }
        return count;
    }

    public void Flush()
    {
        try { FlushBuffers(); }
        catch (Exception ex) { Log.Error(ex, "[Storage] Lỗi flush cuối khi shutdown"); }
    }

    public void Dispose()
    {
        _conn.Close();
        _conn.Dispose();
    }
}
