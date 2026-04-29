using ArbLite.Config;
using ArbLite.Models;
using NetMQ;
using NetMQ.Sockets;
using Serilog;
using System.Text.Json;

namespace ArbLite.Collectors;

public sealed class Mt5Collector
{
    private readonly Mt5Config _cfg;
    private readonly Hub.PriceHub _hub;

    public Mt5Collector(Mt5Config cfg, Hub.PriceHub hub)
    {
        _cfg = cfg;
        _hub = hub;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        int backoff = 1000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Log.Information("[MT5] Kết nối ZMQ SUB tới {Endpoint}", _cfg.ZmqEndpoint);
                using var sock = new SubscriberSocket();
                sock.Connect(_cfg.ZmqEndpoint);
                sock.SubscribeToAnyTopic();
                backoff = 1000;
                Log.Information("[MT5] ZMQ đã kết nối thành công");

                while (!ct.IsCancellationRequested)
                {
                    if (sock.TryReceiveFrameString(TimeSpan.FromMilliseconds(500), out var msg) && msg != null)
                    {
                        try
                        {
                            var tick = ParseTick(msg);
                            if (tick != null) _hub.OnTick(tick);
                        }
                        catch (Exception ex)
                        {
                            Log.Warning(ex, "[MT5] Lỗi parse tick: {Msg}", msg);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Error(ex, "[MT5] Mất kết nối, thử lại sau {Backoff}ms", backoff);
                try { await Task.Delay(backoff, ct); } catch { break; }
                backoff = Math.Min(backoff * 2, 30_000);
            }
        }
        Log.Information("[MT5] Collector đã dừng");
    }

    // JSON format từ MT5 EA: {"symbol":"BTCUSDT","bid":50000.0,"ask":50001.0}
    private static PriceTick? ParseTick(string msg)
    {
        using var doc = JsonDocument.Parse(msg);
        var root = doc.RootElement;

        if (!root.TryGetProperty("symbol", out var symEl)) return null;
        string symbol = symEl.GetString() ?? "";
        if (string.IsNullOrEmpty(symbol)) return null;

        double bid = root.TryGetProperty("bid", out var bidEl) ? bidEl.GetDouble() : 0;
        double ask = root.TryGetProperty("ask", out var askEl) ? askEl.GetDouble() : 0;
        double mid = (bid + ask) / 2.0;

        return new PriceTick(symbol, "MT5", bid, ask, mid,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }
}
