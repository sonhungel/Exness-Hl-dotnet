using ArbLite.Config;
using ArbLite.Models;
using System.Collections.Concurrent;

namespace ArbLite.Hub;

public sealed class SymbolState
{
    public PriceTick? Mt5 { get; set; }
    public PriceTick? Hl { get; set; }
    public FundingRate? Funding { get; set; }
    public double[] RollingBuffer { get; }
    public int BufferPtr { get; set; }
    public int BufferCount { get; set; }

    public SymbolState(int windowSize) => RollingBuffer = new double[windowSize];
}

public sealed class PriceHub
{
    private readonly AppConfig _cfg;
    private readonly ConcurrentDictionary<string, SymbolState> _states = new();
    private readonly ConcurrentDictionary<string, ArbSnapshot> _lastSnapshots = new();

    public event Action<ArbSnapshot>? OnSnapshot;

    public PriceHub(AppConfig cfg)
    {
        _cfg = cfg;
        foreach (var sym in cfg.General.HL_Symbols)
            _states[sym] = new SymbolState(cfg.Detector.RollingWindow);
    }

    public IReadOnlyDictionary<string, ArbSnapshot> LastSnapshots => _lastSnapshots;

    public FundingRate? GetFunding(string symbol)
        => _states.TryGetValue(symbol, out var s) ? s.Funding : null;

    public void OnTick(PriceTick tick)
    {
        if (!_states.TryGetValue(tick.Symbol, out var state)) return;

        if (tick.Source == "MT5")
            state.Mt5 = tick;
        else
            state.Hl = tick;

        if (state.Mt5 == null || state.Hl == null) return;

        long ageDiff = Math.Abs(state.Mt5.ReceivedAt - state.Hl.ReceivedAt);
        if (ageDiff >= _cfg.Mt5.StaleTimeoutMs) return;

        double mt5Mid = state.Mt5.Mid;
        double hlMid  = state.Hl.Mid;
        if (mt5Mid <= 0) return;

        double basisPct = (hlMid - mt5Mid) / mt5Mid * 100.0;

        state.RollingBuffer[state.BufferPtr] = basisPct;
        state.BufferPtr = (state.BufferPtr + 1) % state.RollingBuffer.Length;
        if (state.BufferCount < state.RollingBuffer.Length) state.BufferCount++;

        double zScore = 0;
        int count = state.BufferCount;
        if (count >= 2)
        {
            double mean = 0;
            for (int i = 0; i < count; i++) mean += state.RollingBuffer[i];
            mean /= count;

            double m2 = 0;
            for (int i = 0; i < count; i++)
            {
                double d = state.RollingBuffer[i] - mean;
                m2 += d * d;
            }
            double std = Math.Sqrt(m2 / count);
            zScore = std > 1e-10 ? (basisPct - mean) / std : 0;
        }

        long now       = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long spreadAge = now - Math.Min(state.Mt5.ReceivedAt, state.Hl.ReceivedAt);

        var snap = new ArbSnapshot(tick.Symbol, mt5Mid, hlMid, basisPct, zScore, spreadAge, now);
        _lastSnapshots[tick.Symbol] = snap;
        OnSnapshot?.Invoke(snap);
    }

    public void OnFunding(FundingRate f)
    {
        if (_states.TryGetValue(f.Symbol, out var state))
            state.Funding = f;
    }
}
