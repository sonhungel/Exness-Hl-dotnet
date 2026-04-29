using ArbLite.Alerter;
using ArbLite.Collectors;
using ArbLite.Config;
using ArbLite.Detector;
using ArbLite.Hub;
using ArbLite.Models;
using ArbLite.Storage;
using Serilog;

// ── Cấu hình Serilog sớm để ghi log từ đầu ───────────────────────────────────
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);

    builder.Host.UseSerilog((ctx, lc) => lc
        .ReadFrom.Configuration(ctx.Configuration)
        .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}"));

    var cfg = builder.Configuration.Get<AppConfig>()
              ?? throw new InvalidOperationException("Không đọc được appsettings.json");

    // ── DI ────────────────────────────────────────────────────────────────────
    builder.Services.AddSingleton(cfg);
    builder.Services.AddSingleton<HttpClient>();
    builder.Services.AddSingleton<PriceHub>();
    builder.Services.AddSingleton<ArbStorage>();
    builder.Services.AddSingleton<ArbAlerter>();
    builder.Services.AddSingleton<ArbDetector>();
    builder.Services.AddSignalR();
    builder.Services.AddSingleton<DashboardBroadcaster>();

    var app = builder.Build();

    // ── Static files + SignalR hub ────────────────────────────────────────────
    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.MapHub<DashboardHub>("/hub");

    // ── REST API ──────────────────────────────────────────────────────────────
    app.MapGet("/api/status", () => Results.Ok(new
    {
        status  = "running",
        utcTime = DateTime.UtcNow,
        version = "1.0.0"
    }));

    app.MapGet("/api/state", (PriceHub hub, ArbStorage storage) => Results.Ok(new
    {
        snapshots = hub.LastSnapshots.Values
            .OrderBy(s => s.Symbol)
            .Select(s => new
            {
                s.Symbol, s.Mt5Mid, s.HlMid,
                s.BasisPct, s.ZScore, s.SpreadAgeMs, s.Timestamp
            }),
        signals = storage.GetRecentSignals(30)
    }));

    app.MapGet("/api/signals", (ArbStorage storage, int limit = 100) =>
        Results.Ok(storage.GetRecentSignals(limit)));

    // ── Resolve singletons + wire events ────────────────────────────────────
    var hub         = app.Services.GetRequiredService<PriceHub>();
    var detector    = app.Services.GetRequiredService<ArbDetector>();   // constructor subscribes hub.OnSnapshot
    var broadcaster = app.Services.GetRequiredService<DashboardBroadcaster>();
    var storage     = app.Services.GetRequiredService<ArbStorage>();
    var http        = app.Services.GetRequiredService<HttpClient>();

    hub.OnSnapshot      += snap => _ = broadcaster.BroadcastSnapshot(snap);
    detector.OnSignal   += sig  => _ = broadcaster.BroadcastSignal(sig);

    var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    var ct       = lifetime.ApplicationStopping;

    // ── Khởi động collectors ──────────────────────────────────────────────────
    var mt5 = new Mt5Collector(cfg.Mt5, hub);
    var hl  = new HlCollector(cfg.Hyperliquid, hub, cfg.General.HL_Symbols, http);

    _ = Task.Run(() => mt5.RunAsync(ct),           ct);
    _ = Task.Run(() => hl.RunPriceAsync(ct),       ct);
    _ = Task.Run(() => hl.RunFundingAsync(ct),     ct);
    _ = Task.Run(() => storage.RunSnapshotAsync(ct), ct);

    Log.Information("=== ArbLite khởi động — Dashboard: http://localhost:3000 ===");
    Log.Information("Theo dõi {Count} cặp: {Symbols}",
        cfg.General.HL_Symbols.Count, string.Join(", ", cfg.General.HL_Symbols));

    await app.RunAsync();

    // ── Graceful shutdown ─────────────────────────────────────────────────────
    storage.Flush();
    Log.Information("=== ArbLite đã dừng ===");
}
catch (Exception ex)
{
    Log.Fatal(ex, "ArbLite crash khi khởi động");
}
finally
{
    Log.CloseAndFlush();
}
