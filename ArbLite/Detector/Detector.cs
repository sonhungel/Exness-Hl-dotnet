using ArbLite.Alerter;
using ArbLite.Config;
using ArbLite.Models;
using ArbLite.Storage;
using Serilog;

namespace ArbLite.Detector;

public sealed class ArbDetector
{
    private readonly AppConfig _cfg;
    private readonly Hub.PriceHub _hub;
    private readonly ArbAlerter _alerter;
    private readonly ArbStorage _storage;

    private readonly Dictionary<string, Queue<double>> _confirmWindows = new();
    private readonly Dictionary<string, long> _cooldownMap = new();

    public event Action<ArbSignal>? OnSignal;

    public ArbDetector(AppConfig cfg, Hub.PriceHub hub, ArbAlerter alerter, ArbStorage storage)
    {
        _cfg     = cfg;
        _hub     = hub;
        _alerter = alerter;
        _storage = storage;
        hub.OnSnapshot += HandleSnapshot;
    }

    private void HandleSnapshot(ArbSnapshot snap)
    {
        if (!_confirmWindows.TryGetValue(snap.Symbol, out var window))
        {
            window = new Queue<double>();
            _confirmWindows[snap.Symbol] = window;
        }

        window.Enqueue(snap.ZScore);
        while (window.Count > _cfg.Detector.ConfirmationTicks)
            window.Dequeue();

        if (window.Count < _cfg.Detector.ConfirmationTicks) return;
        if (!window.All(z => Math.Abs(z) > _cfg.Detector.ZScoreThreshold)) return;

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_cooldownMap.TryGetValue(snap.Symbol, out long last) &&
            now - last < _cfg.Detector.AlertCooldownMs) return;

        var signal = Score(snap);
        OnSignal?.Invoke(signal);
        _storage.EnqueueSignal(signal);

        if (signal.Score >= _cfg.Detector.MinScore)
        {
            _cooldownMap[snap.Symbol] = now;
            _ = Task.Run(() => _alerter.SendAsync(signal));
            Log.Information(
                "[Detector] 🔔 {Symbol} Tier={Tier} Score={Score:F1} Basis={Basis:+0.000;-0.000}% Z={Z:F2}σ Hành động: {Action}",
                signal.Symbol, signal.Tier, signal.Score, signal.BasisPct, signal.ZScore, signal.Action);
        }
    }

    private ArbSignal Score(ArbSnapshot snap)
    {
        var scr        = _cfg.Scorer;
        var funding    = _hub.GetFunding(snap.Symbol);
        double apr     = funding?.Apr ?? 0;
        double rate8h  = funding?.Rate8h ?? 0;

        double cZscore  = Clamp(Math.Abs(snap.ZScore)   / 4.0,          0, 1) * scr.WZscore  * 100;
        double cBasis   = Clamp(Math.Abs(snap.BasisPct)  / scr.BasisCap,  0, 1) * scr.WBasis   * 100;
        double cFunding = Clamp(Math.Abs(apr)             / scr.FundingCap, 0, 1) * scr.WFunding * 100;
        double cLiq     = scr.WLiquidity * 100 * 0.7;

        // Align bonus: basis và funding cùng chiều → giao dịch không rõ ràng → penalty
        double alignBonus = Math.Sign(snap.BasisPct) != Math.Sign(rate8h) ? 1.15 : 0.70;

        double secsToEpoch = Collectors.HlCollector.SecondsToNextEpoch();
        double minsToEpoch = secsToEpoch / 60.0;
        double epochDecay  = minsToEpoch < 5  ? 1.20
                           : minsToEpoch < 20 ? 1.10
                           : minsToEpoch < 40 ? 1.00 : 0.85;

        double score = Clamp((cZscore + cBasis + cFunding + cLiq) * alignBonus * epochDecay, 0, 100);
        string tier  = score >= 75 ? "S" : score >= 55 ? "A" : score >= 35 ? "B" : "C";

        // Hành động giao dịch: basis dương → HL đắt hơn MT5
        string action = snap.BasisPct > 0 ? "MUA MT5 / BÁN HL" : "BÁN MT5 / MUA HL";

        var components = new Dictionary<string, double>
        {
            ["zScore"]   = Math.Round(cZscore, 3),
            ["basis"]    = Math.Round(cBasis, 3),
            ["funding"]  = Math.Round(cFunding, 3),
            ["liquidity"]= Math.Round(cLiq, 3)
        };

        return new ArbSignal(snap.Symbol, Math.Round(score, 2), tier,
            snap.BasisPct, snap.ZScore, apr,
            alignBonus, epochDecay, action, components, snap.Timestamp);
    }

    private static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));
}
