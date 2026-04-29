using ArbLite.Config;
using ArbLite.Models;
using Serilog;

namespace ArbLite.Alerter;

public sealed class ArbAlerter
{
    private readonly AlerterConfig _cfg;
    private readonly HttpClient _http;
    private readonly Dictionary<string, long> _rateLimitMap = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    public ArbAlerter(AppConfig cfg, HttpClient http)
    {
        _cfg  = cfg.Alerter;
        _http = http;
    }

    public async Task SendAsync(ArbSignal sig)
    {
        await _lock.WaitAsync();
        bool allowed;
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            allowed = !_rateLimitMap.TryGetValue(sig.Symbol, out long last) ||
                      now - last >= _cfg.RateLimitMs;
            if (allowed) _rateLimitMap[sig.Symbol] = now;
        }
        finally { _lock.Release(); }

        if (!allowed) return;

        Console.WriteLine($"[Alerter] {sig.Symbol} | Score: {sig.Score:F1} | Tier: {sig.Tier} | Action: {sig.Action}");

        string icon      = sig.Tier == "S" ? "🔴" : "🟡";
        string alignIcon = sig.AlignBonus > 1.0 ? "✅" : "❌";
        string msgText   =
            $"{icon} *{sig.Symbol}* | Score: {sig.Score:F1}/100 | Tier {sig.Tier}\n" +
            $"Basis: {sig.BasisPct:+0.000;-0.000}% | Z: {sig.ZScore:F2}σ\n" +
            $"Funding: {sig.FundingApr:+0.0;-0.0}% APR | Align: {alignIcon}\n" +
            $"→ {sig.Action}";

        bool hasTelegram = !string.IsNullOrEmpty(_cfg.TelegramBotToken) &&
                           !string.IsNullOrEmpty(_cfg.TelegramChatId);

        if (hasTelegram && (sig.Tier == "S" || sig.Tier == "A"))
            await SendTelegramAsync(msgText);

        if (!string.IsNullOrEmpty(_cfg.WebhookUrl) && sig.Tier == "S")
            await SendWebhookAsync(sig);
    }

    private async Task SendTelegramAsync(string text)
    {
        string url = $"https://api.telegram.org/bot{_cfg.TelegramBotToken}/sendMessage";
        var body   = new { chat_id = _cfg.TelegramChatId, text, parse_mode = "Markdown" };

        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var resp = await _http.PostAsJsonAsync(url, body);
                if (resp.IsSuccessStatusCode) return;
                Log.Warning("[Alerter] Telegram HTTP {Status}", resp.StatusCode);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Alerter] Telegram thử lần {N}", attempt + 1);
            }
            if (attempt < 2)
                await Task.Delay(1000 * (int)Math.Pow(2, attempt));
        }
    }

    private async Task SendWebhookAsync(ArbSignal sig)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var resp = await _http.PostAsJsonAsync(_cfg.WebhookUrl, sig);
                if (resp.IsSuccessStatusCode) return;
                Log.Warning("[Alerter] Webhook HTTP {Status}", resp.StatusCode);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Alerter] Webhook thử lần {N}", attempt + 1);
            }
            if (attempt < 2)
                await Task.Delay(1000 * (int)Math.Pow(2, attempt));
        }
    }
}
