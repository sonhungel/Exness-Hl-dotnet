using ArbLite.Config;
using ArbLite.Models;
using Serilog;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ArbLite.Collectors;

public sealed class HlCollector
{
    private readonly HyperliquidConfig _cfg;
    private readonly Hub.PriceHub _hub;
    private readonly List<string> _symbols;
    private readonly HttpClient _http;

    public HlCollector(HyperliquidConfig cfg, Hub.PriceHub hub, List<string> symbols, HttpClient http)
    {
        _cfg    = cfg;
        _hub    = hub;
        _symbols = symbols;
        _http   = http;
    }

    // ─── WebSocket allMids ────────────────────────────────────────────────────

    public async Task RunPriceAsync(CancellationToken ct)
    {
        int backoff = 1000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Log.Information("[HL] Kết nối WebSocket tới {Url}", _cfg.WsUrl);
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(_cfg.WsUrl), ct);

                var sub = JsonSerializer.Serialize(new
                {
                    method = "subscribe",
                    subscription = new { type = "allMids" }
                });
                await ws.SendAsync(Encoding.UTF8.GetBytes(sub), WebSocketMessageType.Text, true, ct);
                backoff = 1000;
                Log.Information("[HL] WebSocket đã kết nối, đang nhận allMids");

                var buffer = new byte[131_072];
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(buffer, ct);
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close) break;

                    try { ParseAllMids(ms.ToArray()); }
                    catch (Exception ex) { Log.Warning(ex, "[HL] Lỗi parse allMids"); }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Error(ex, "[HL] WebSocket mất kết nối, thử lại sau {Backoff}ms", backoff);
                try { await Task.Delay(backoff, ct); } catch { break; }
                backoff = Math.Min(backoff * 2, 30_000);
            }
        }
        Log.Information("[HL] Price collector đã dừng");
    }

    private void ParseAllMids(byte[] data)
    {
        using var doc  = JsonDocument.Parse(data);
        var root       = doc.RootElement;

        // Bỏ qua heartbeat và các message khác
        if (!root.TryGetProperty("data", out var dataEl)) return;
        if (!dataEl.TryGetProperty("mids", out var midsEl)) return;

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var prop in midsEl.EnumerateObject())
        {
            // HL trả về tên không có USDT (e.g. "BTC") → convert
            string rawName = prop.Name;
            string symbol  = rawName.EndsWith("USDT", StringComparison.OrdinalIgnoreCase)
                ? rawName : rawName + "USDT";

            if (!_symbols.Contains(symbol)) continue;
            if (!double.TryParse(prop.Value.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double mid)) continue;

            _hub.OnTick(new PriceTick(symbol, "HL", mid, mid, mid, now));
        }
    }

    // ─── Funding rate poll ────────────────────────────────────────────────────

    public async Task RunFundingAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollFundingAsync(ct);
                double secsToEpoch = SecondsToNextEpoch();
                int interval = secsToEpoch < _cfg.EpochProximityMinutes * 60
                    ? _cfg.FundingPollFastMs
                    : _cfg.FundingPollIntervalMs;
                Log.Debug("[HL] Funding poll xong — chờ {Interval}ms (epoch còn {Secs:F0}s)", interval, secsToEpoch);
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Error(ex, "[HL] Lỗi funding poll, thử lại sau 5s");
                try { await Task.Delay(5_000, ct); } catch { break; }
            }
        }
        Log.Information("[HL] Funding collector đã dừng");
    }

    private async Task PollFundingAsync(CancellationToken ct)
    {
        var resp = await _http.PostAsJsonAsync(_cfg.RestUrl, new { type = "metaAndAssetCtxs" }, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Response: [ {universe:[...]}, [{funding:"..",nextFundingTime:...},...] ]
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 2) return;
        var universe = root[0].TryGetProperty("universe", out var u) ? u : default;
        var ctxs     = root[1];
        if (universe.ValueKind != JsonValueKind.Array) return;

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int idx  = 0;
        foreach (var asset in universe.EnumerateArray())
        {
            if (idx >= ctxs.GetArrayLength()) break;
            string name   = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
            string symbol = name.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) ? name : name + "USDT";

            if (_symbols.Contains(symbol))
            {
                var ctx    = ctxs[idx];
                string rStr = ctx.TryGetProperty("funding", out var fEl) ? fEl.GetString() ?? "0" : "0";
                double rate8h = double.Parse(rStr, CultureInfo.InvariantCulture);
                double apr    = rate8h * 3 * 365 * 100;
                long nextFt   = ctx.TryGetProperty("nextFundingTime", out var nftEl) ? nftEl.GetInt64() : 0;
                _hub.OnFunding(new FundingRate(symbol, rate8h, apr, nextFt, now));
            }
            idx++;
        }
    }

    internal static double SecondsToNextEpoch()
    {
        var now    = DateTime.UtcNow;
        DateTime? next = null;
        foreach (int h in new[] { 0, 8, 16 })
        {
            var candidate = now.Date.AddHours(h);
            if (candidate > now) { next = candidate; break; }
        }
        next ??= now.Date.AddDays(1);
        return (next.Value - now).TotalSeconds;
    }
}
