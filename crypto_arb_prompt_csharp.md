# Crypto Arb Monitor — Vibe Coding Prompt (C# .NET)

Build a real-time crypto arbitrage monitor. Single .NET process, production-ready, output toàn bộ code trong 1 lần.

---

## Stack & constraints

- **C# 12 / .NET 8**, single process, không Kafka, không Redis, không Docker
- `NetMQ` (ZMQ SUB), `Websocket-Sharp` hoặc `System.Net.WebSockets` (WS client), `Microsoft.Data.Sqlite` (SQLite WAL), `Serilog` (logging), `System.Net.Http.HttpClient` (REST)
- Config: `appsettings.json`. State: in-memory `ConcurrentDictionary`. Persist: SQLite WAL. Deploy: systemd unit hoặc Windows Service.
- 20 trading pairs, ~40 ticks/s, target latency < 2s end-to-end, RAM < 150MB

---

## Project structure

```
ArbLite/
├── ArbLite.csproj
├── appsettings.json
├── Program.cs                  # Entry point: Host build, DI, graceful shutdown (CancellationToken)
├── Config/
│   └── AppConfig.cs            # POCO classes bind từ appsettings.json
├── Models/
│   └── Models.cs               # PriceTick, FundingRate, ArbSnapshot, ArbSignal (records)
├── Hub/
│   └── PriceHub.cs             # PriceHub: merge ticks, rolling z-score, event Action<ArbSnapshot>
├── Collectors/
│   ├── Mt5Collector.cs         # NetMQ SUB → PriceTick → hub.OnTick()
│   └── HlCollector.cs          # WS allMids + HttpClient funding poll → hub.OnTick() / hub.OnFunding()
├── Detector/
│   └── Detector.cs             # confirmation window + cooldown + scorer → ArbSignal
├── Alerter/
│   └── Alerter.cs              # Telegram (tier S+A) + webhook (tier S), rate-limit per symbol
├── Storage/
│   └── Storage.cs              # Microsoft.Data.Sqlite: prepared statements, batch insert
├── arb-monitor.service
└── README.md
```

---

## appsettings.json spec

```json
{
  "General": {
    "Symbols": [
      "BTCUSDT","ETHUSDT","SOLUSDT","XRPUSDT","DOGEUSDT",
      "ADAUSDT","AVAXUSDT","DOTUSDT","LINKUSDT","MATICUSDT",
      "UNIUSDT","ATOMUSDT","NEARUSDT","APTUSDT","ARBUSDT",
      "OPUSDT","SUIUSDT","SEIUSDT","TIAUSDT","JUPUSDT"
    ]
  },
  "Mt5": {
    "ZmqEndpoint": "tcp://127.0.0.1:5555",
    "StaleTimeoutMs": 3000
  },
  "Hyperliquid": {
    "WsUrl": "wss://api.hyperliquid.xyz/ws",
    "RestUrl": "https://api.hyperliquid.xyz/info",
    "FundingPollIntervalMs": 60000,
    "FundingPollFastMs": 10000,
    "EpochProximityMinutes": 5
  },
  "Detector": {
    "ZScoreThreshold": 2.5,
    "ConfirmationTicks": 3,
    "RollingWindow": 100,
    "FundingAprThreshold": 50.0,
    "FundingCriticalApr": 100.0,
    "AlertCooldownMs": 120000,
    "MinScore": 35.0
  },
  "Scorer": {
    "WZscore": 0.30,
    "WBasis": 0.20,
    "WFunding": 0.25,
    "WLiquidity": 0.15,
    "BasisCap": 1.5,
    "FundingCap": 150.0
  },
  "Alerter": {
    "TelegramBotToken": "",
    "TelegramChatId": "",
    "WebhookUrl": "",
    "RateLimitMs": 30000
  },
  "Storage": {
    "DbPath": "arb_data.db",
    "SnapshotIntervalMs": 300000
  }
}
```

---

## Models (`Models/Models.cs`)

```csharp
// Dùng record cho immutability, struct cho hot-path ticks
public record PriceTick(string Symbol, string Source, double Bid, double Ask, double Mid, long ReceivedAt);
public record FundingRate(string Symbol, double Rate8h, double Apr, long NextFundingTime, long UpdatedAt);
public record ArbSnapshot(string Symbol, double Mt5Mid, double HlMid, double BasisPct, double ZScore, long SpreadAgeMs, long Timestamp);
public record ArbSignal(string Symbol, double Score, string Tier, double BasisPct, double ZScore,
    double FundingApr, double AlignBonus, double EpochDecay, string Action,
    Dictionary<string, double> Components, long Timestamp);
```

---

## Core logic

**PriceHub** (`Hub/PriceHub.cs`)
- `ConcurrentDictionary<string, SymbolState>` — thread-safe state per symbol.
- `SymbolState`: `PriceTick? Mt5`, `PriceTick? Hl`, `FundingRate? Funding`, `double[] RollingBuffer` (circular array, size=RollingWindow), `int BufferPtr`, `int BufferCount`.
- `void OnTick(PriceTick tick)`:
  - Update state.Mt5 hoặc state.Hl.
  - Nếu cả 2 không null và `Math.Abs(Mt5.ReceivedAt - Hl.ReceivedAt) < StaleTimeoutMs`:
    - `basisPct = (hlMid - mt5Mid) / mt5Mid * 100`
    - Append vào circular buffer → tính `mean`, `std` (Welford online algorithm hoặc simple loop)
    - `zScore = (basisPct - mean) / std`
    - Raise `event Action<ArbSnapshot> OnSnapshot`
- `void OnFunding(FundingRate f)`: update state.Funding.
- **Không có async I/O trong OnTick** — fire-and-forget event, subscriber chạy sync.

**Detector** (`Detector/Detector.cs`)
- Subscribe `hub.OnSnapshot += HandleSnapshot`.
- Per-symbol: `Queue<double> confirmWindow` (maxSize=ConfirmationTicks), `Dictionary<string, long> cooldownMap`.
- `void HandleSnapshot(ArbSnapshot snap)`:
  - Enqueue zScore, dequeue nếu > max. Check tất cả phần tử `|z| > threshold`.
  - Cooldown check: `DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - last < AlertCooldownMs`.
  - Gọi `Score(snap)` → `ArbSignal` → nếu score >= MinScore: `alerter.SendAsync(signal)` (fire-and-forget `_ = Task.Run(...)`).
- Scorer:
  ```csharp
  static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));

  double cZscore  = Clamp(Math.Abs(z) / 4.0, 0, 1) * cfg.WZscore * 100;
  double cBasis   = Clamp(Math.Abs(basisPct) / cfg.BasisCap, 0, 1) * cfg.WBasis * 100;
  double cFunding = Clamp(Math.Abs(fundingApr) / cfg.FundingCap, 0, 1) * cfg.WFunding * 100;
  double cLiq     = cfg.WLiquidity * 100 * 0.7; // static placeholder

  double alignBonus  = Math.Sign(basisPct) != Math.Sign(fundingRate8h) ? 1.15 : 0.70;
  // epochDecay: minsToEpoch <5→1.20, <20→1.10, <40→1.00, else→0.85
  double score = Clamp((cZscore+cBasis+cFunding+cLiq) * alignBonus * epochDecay, 0, 100);

  // tier: S≥75→webhook+Telegram | A≥55→Telegram | B≥35→log | C→drop
  string tier = score >= 75 ? "S" : score >= 55 ? "A" : score >= 35 ? "B" : "C";
  ```

**Collectors**

`Mt5Collector.cs`:
- `NetMQ.Sockets.SubscriberSocket` SUB, connect tới ZmqEndpoint.
- Loop: `sock.TryReceiveFrameString(timeout, out string msg)` → parse JSON → `hub.OnTick(tick)`.
- Reconnect: catch exception → log → `Task.Delay(backoff)` → retry (backoff: 1s/2s/4s/.../30s cap).
- Chạy trên `Task.Run` background thread.

`HlCollector.cs`:
- **WS price**: `ClientWebSocket` → connect → send subscribe JSON → receive loop `ReceiveAsync` → parse `allMids` → `hub.OnTick()`. `ws.State != WebSocketState.Open` → reconnect.
- **Funding poll**: `PeriodicTimer` với dynamic interval. `HttpClient.PostAsJsonAsync(restUrl, body)` → parse `metaAndAssetCtxs` → `hub.OnFunding()`. Switch interval: `SecondsToNextEpoch() < epochProximityMinutes * 60` → dùng fast interval.
- Epoch calc: `DateTime.UtcNow` → tìm next 0h/8h/16h UTC → `(next - now).TotalSeconds`.

**Alerter** (`Alerter/Alerter.cs`)
- `HttpClient` singleton (inject từ DI).
- `Dictionary<string, long> rateLimitMap`.
- `async Task SendAsync(ArbSignal sig)`:
  - Rate limit check.
  - Format Telegram message:
    ```
    🔴/🟡 *SYMBOL* | Score: X/100 | Tier S/A
    Basis: +0.123% | Z: 2.8σ
    Funding: +65% APR | Align: ✅/❌
    → action
    ```
  - `PostAsJsonAsync` tới Telegram API. Retry 3 lần với `Task.Delay(1000 * 2^attempt)`.
  - Tier S: cũng POST webhook JSON.

**Storage** (`Storage/Storage.cs`)
- `SqliteConnection` mở 1 lần, WAL mode: `PRAGMA journal_mode=WAL`.
- Prepared statements trong constructor:
  ```sql
  INSERT INTO signals (timestamp,symbol,score,tier,basis_pct,z_score,funding_apr,align_bonus,epoch_decay,action,components) VALUES (...)
  INSERT INTO ticks (timestamp,symbol,source,mid) VALUES (...)
  ```
- `ConcurrentQueue<PriceTick> tickBuffer` — collectors enqueue, snapshot task dequeue + batch insert trong transaction.
- `async Task RunSnapshotAsync(CancellationToken ct)`: `PeriodicTimer` mỗi SnapshotIntervalMs → drain buffer → `BEGIN TRANSACTION` → insert all → `COMMIT`.
- `void Flush()`: sync drain trong shutdown path.

**Entry point** (`Program.cs`)
```csharp
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
// POSIX SIGTERM
AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();

var cfg = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json").Build()
    .Get<AppConfig>()!;

Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateLogger();

var httpClient = new HttpClient();
var storage    = new Storage(cfg.Storage);
var hub        = new PriceHub(cfg);
var alerter    = new Alerter(cfg.Alerter, httpClient);
var detector   = new Detector(cfg, hub, alerter, storage);
var mt5        = new Mt5Collector(cfg.Mt5, hub);
var hl         = new HlCollector(cfg.Hyperliquid, hub, cfg.General.Symbols, httpClient);

var tasks = new[]
{
    mt5.RunAsync(cts.Token),
    hl.RunPriceAsync(cts.Token),
    hl.RunFundingAsync(cts.Token),
    storage.RunSnapshotAsync(cts.Token),
};

await Task.WhenAll(tasks);
storage.Flush();
Log.CloseAndFlush();
```

---

## ArbLite.csproj

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>false</AllowUnsafeBlocks>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="NetMQ"                        Version="4.0.1.13" />
    <PackageReference Include="Microsoft.Data.Sqlite"        Version="8.0.0" />
    <PackageReference Include="Serilog"                      Version="4.0.0" />
    <PackageReference Include="Serilog.Sinks.Console"        Version="6.0.0" />
    <PackageReference Include="Microsoft.Extensions.Configuration.Json" Version="8.0.0" />
    <PackageReference Include="Microsoft.Extensions.Http"    Version="8.0.0" />
  </ItemGroup>
</Project>
```

---

## Deploy

**`arb-monitor.service`**
```ini
[Unit]
Description=Crypto Arb Monitor (.NET)
After=network.target

[Service]
User=arb
WorkingDirectory=/opt/arb-lite
ExecStart=/opt/arb-lite/ArbLite
Restart=on-failure
RestartSec=10

[Install]
WantedBy=multi-user.target
```

> Publish self-contained: `dotnet publish -c Release -r linux-x64 --self-contained true -o /opt/arb-lite`
> Windows Service: thêm `UseWindowsService()` vào Host builder.

---

## Output yêu cầu

Xuất toàn bộ code, đầy đủ từng file, không placeholder, không `// TODO`. Mỗi file compile được ngay. Nullable enabled — không có warning. Error handling có retry. Graceful shutdown qua CancellationToken hoàn chỉnh.
