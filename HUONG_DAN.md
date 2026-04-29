# ArbLite — Hướng Dẫn Sử Dụng

## Mục lục
1. [Tổng quan hệ thống](#1-tổng-quan)
2. [Yêu cầu cài đặt](#2-yêu-cầu)
3. [Cấu hình](#3-cấu-hình)
4. [Chạy cục bộ (Development)](#4-chạy-cục-bộ)
5. [Deploy Linux (systemd)](#5-deploy-linux)
6. [Deploy Windows Service](#6-deploy-windows-service)
7. [Dashboard](#7-dashboard)
8. [Tích hợp MT5 EA](#8-mt5-ea)
9. [Telegram Alert](#9-telegram-alert)
10. [Giải thích tín hiệu](#10-giải-thích-tín-hiệu)
11. [Troubleshooting](#11-troubleshooting)

---

## 1. Tổng quan

ArbLite là hệ thống giám sát chênh lệch giá (arbitrage) real-time giữa **MT5 (Exness)** và **Hyperliquid** cho 20 cặp tiền crypto.

```
MT5 EA ──[ZMQ pub]──► Mt5Collector ──►┐
                                       ├──► PriceHub ──► Detector ──► Alerter (Telegram)
Hyperliquid WS ───────► HlCollector ──►┘        │
                                                 ▼
                                           DashboardHub (SignalR)
                                                 │
                                           Browser Dashboard
                                                 │
                                           SQLite (lưu trữ)
```

**Chỉ số chính:**
- **Basis%** = (Giá HL - Giá MT5) / Giá MT5 × 100
- **Z-Score** = (basis - mean) / std của 100 ticks gần nhất
- **Score** = tổng hợp Z-score + Basis + Funding + Liquidity × align bonus × epoch decay

**Tier tín hiệu:**
| Tier | Score | Hành động |
|------|-------|-----------|
| S    | ≥ 75  | Telegram + Webhook |
| A    | ≥ 55  | Telegram |
| B    | ≥ 35  | Log file |
| C    | < 35  | Bỏ qua |

---

## 2. Yêu cầu

### Phần mềm
- **.NET 8 SDK** — [download](https://dotnet.microsoft.com/download/dotnet/8)
- **MT5** với EA ZMQ publisher (xem mục 8)
- (Tuỳ chọn) **Telegram Bot** để nhận cảnh báo

### Kiểm tra .NET
```bash
dotnet --version   # phải >= 8.0
```

---

## 3. Cấu hình

Sửa file `ArbLite/appsettings.json`:

### MT5 ZMQ
```json
"Mt5": {
  "ZmqEndpoint": "tcp://127.0.0.1:5555",  // địa chỉ ZMQ publisher của EA
  "StaleTimeoutMs": 3000                   // bỏ qua nếu 2 nguồn lệch nhau > 3s
}
```

### Hyperliquid
```json
"Hyperliquid": {
  "FundingPollIntervalMs": 60000,   // poll funding rate 60s/lần (bình thường)
  "FundingPollFastMs": 10000,       // 10s/lần khi gần epoch (< 5 phút)
  "EpochProximityMinutes": 5        // ngưỡng "gần epoch"
}
```

### Bộ phát hiện
```json
"Detector": {
  "ZScoreThreshold": 2.5,     // Z-score tối thiểu để xét tín hiệu
  "ConfirmationTicks": 3,     // cần 3 ticks liên tiếp đều vượt ngưỡng
  "RollingWindow": 100,       // cửa sổ tính mean/std
  "AlertCooldownMs": 120000,  // chờ 2 phút trước khi alert lại cùng symbol
  "MinScore": 35.0            // score tối thiểu để gửi alert
}
```

### Telegram (tuỳ chọn)
```json
"Alerter": {
  "TelegramBotToken": "123456:ABC-DEF...",
  "TelegramChatId": "-100123456789",
  "WebhookUrl": "https://your-server/webhook",  // tuỳ chọn, chỉ tier S
  "RateLimitMs": 30000   // tối đa 1 alert/30s mỗi symbol
}
```

### Symbols
Mặc định 20 cặp. Thêm/bớt trong `General.Symbols`. Tên phải khớp với cả MT5 và Hyperliquid.

---

## 4. Chạy cục bộ (Development)

```bash
# Clone / mở thư mục
cd ArbLite

# Restore packages
dotnet restore

# Chạy
dotnet run

# Hoặc build trước rồi chạy
dotnet build -c Release
dotnet run -c Release
```

Dashboard sẽ mở tại: **http://localhost:5000**

Logs xuất ra console:
```
[09:15:23 INF] === ArbLite khởi động — Dashboard: http://localhost:5000 ===
[09:15:23 INF] Theo dõi 20 cặp: BTCUSDT, ETHUSDT, ...
[09:15:24 INF] [HL] WebSocket đã kết nối, đang nhận allMids
[09:15:24 WRN] [MT5] Lỗi kết nối, thử lại sau 1000ms   ← bình thường nếu chưa có MT5
```

---

## 5. Deploy Linux (systemd)

### Bước 1: Publish self-contained
```bash
dotnet publish ArbLite -c Release -r linux-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -o /opt/arb-lite
```

### Bước 2: Tạo user chuyên dụng
```bash
sudo useradd -r -s /bin/false arb
sudo chown -R arb:arb /opt/arb-lite
sudo chmod +x /opt/arb-lite/ArbLite
```

### Bước 3: Cài systemd service
```bash
sudo cp /opt/arb-lite/arb-monitor.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable arb-monitor
sudo systemctl start arb-monitor
```

### Bước 4: Kiểm tra
```bash
sudo systemctl status arb-monitor
sudo journalctl -u arb-monitor -f   # xem log real-time
```

### Cập nhật
```bash
sudo systemctl stop arb-monitor
dotnet publish ArbLite -c Release -r linux-x64 --self-contained true -o /opt/arb-lite
sudo systemctl start arb-monitor
```

---

## 6. Deploy Windows Service

### Bước 1: Thêm Windows Service support

Sửa `Program.cs`, thêm trước `builder.Build()`:
```csharp
builder.Host.UseWindowsService(options =>
{
    options.ServiceName = "ArbLite Monitor";
});
```

Thêm package vào `.csproj`:
```xml
<PackageReference Include="Microsoft.Extensions.Hosting.WindowsServices" Version="8.0.0" />
```

### Bước 2: Publish
```powershell
dotnet publish ArbLite -c Release -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -o C:\arb-lite
```

### Bước 3: Đăng ký service (PowerShell Admin)
```powershell
New-Service -Name "ArbLite" `
  -DisplayName "ArbLite Crypto Arb Monitor" `
  -BinaryPathName "C:\arb-lite\ArbLite.exe" `
  -StartupType Automatic

Start-Service ArbLite
Get-Service ArbLite
```

### Logs
```powershell
Get-EventLog -LogName Application -Source "ArbLite" -Newest 50
```

---

## 7. Dashboard

Truy cập **http://localhost:5000** (hoặc IP server của bạn).

### Các thành phần

**Header:**
- Logo + phiên bản
- Đồng hồ UTC real-time
- Chấm xanh/đỏ = trạng thái kết nối SignalR

**Epoch timer:**
- Đếm ngược đến epoch funding tiếp theo (0h/8h/16h UTC)
- Thanh tiến trình và nhãn trạng thái

**Stats bar:**
- Symbols Active: số cặp đang nhận dữ liệu (< 3s trễ)
- Signals Hôm nay: số tín hiệu đã phát hiện trong session
- Max |Basis|: basis lớn nhất hiện tại
- Max |Z-Score|: z-score lớn nhất hiện tại
- Last Signal: symbol vừa phát tín hiệu

**Bảng giá:**
| Cột | Ý nghĩa |
|-----|---------|
| Symbol | Tên cặp (bấm header để sort) |
| MT5 Giá | Giá mid từ MT5/Exness |
| HL Giá | Giá mid từ Hyperliquid |
| Basis % | Chênh lệch % (xanh=dương, đỏ=âm) |
| Z-Score | Số sigma so với mean 100 ticks (vàng≥1.5σ, đỏ≥2.5σ) |
| Funding APR | Lãi suất funding annualized |
| Cập nhật | Độ tuổi dữ liệu (cam = stale) |
| Trạng thái | Chấm xanh=live, cam=stale, đỏ=chết |

**Tín hiệu (phải):**
- Mỗi tín hiệu hiển thị: Symbol, Tier badge, Score (0-100), thanh điểm, các chỉ số chi tiết, hành động đề xuất

### REST API
```
GET /api/status         → trạng thái server
GET /api/state          → giá hiện tại + 30 tín hiệu gần nhất
GET /api/signals?limit=N → N tín hiệu mới nhất từ DB
```

---

## 8. MT5 EA

EA cần publish tick qua ZeroMQ. Ví dụ MQL5 tối giản:

```mql5
#include <Zmq/Zmq.mqh>

Context ctx;
Socket  pub(ctx, ZMQ_PUB);

int OnInit() {
    pub.bind("tcp://*:5555");
    return INIT_SUCCEEDED;
}

void OnTick() {
    string sym  = Symbol();
    double bid  = SymbolInfoDouble(sym, SYMBOL_BID);
    double ask  = SymbolInfoDouble(sym, SYMBOL_ASK);
    string json = StringFormat("{\"symbol\":\"%s\",\"bid\":%.5f,\"ask\":%.5f}", sym, bid, ask);
    ZmqMsg msg(json);
    pub.send(msg);
}
```

**Lưu ý:**
- Cần thư viện `mql5-zmq` (https://github.com/dingmaotu/mql5-zmq)
- Symbol trong EA phải khớp với `appsettings.json` (e.g. `BTCUSDT`)
- Nếu symbol Exness có suffix (e.g. `BTCUSDTm`) cần strip trong EA trước khi gửi

---

## 9. Telegram Alert

### Tạo bot
1. Nhắn `/newbot` cho `@BotFather` trên Telegram
2. Lấy **Bot Token** (dạng `123456:ABC-DEFxxx`)
3. Thêm bot vào group/channel
4. Lấy Chat ID: gọi `https://api.telegram.org/bot{TOKEN}/getUpdates`

### Điền vào config
```json
"Alerter": {
  "TelegramBotToken": "123456:ABC-DEFxxx",
  "TelegramChatId":   "-100987654321"
}
```

### Mẫu tin nhắn
```
🔴 *BTCUSDT* | Score: 82.3/100 | Tier S
Basis: +0.234% | Z: 3.12σ
Funding: +87.5% APR | Align: ✅
→ MUA MT5 / BÁN HL
```

---

## 10. Giải thích tín hiệu

### Basis %
```
Basis = (HL_price - MT5_price) / MT5_price × 100
```
- **Basis > 0**: HL đắt hơn MT5 → MUA MT5, BÁN HL
- **Basis < 0**: MT5 đắt hơn HL → BÁN MT5, MUA HL

### Z-Score
Đo độ lệch chuẩn của basis so với 100 ticks gần nhất:
- |Z| < 1.5σ: bình thường
- 1.5σ ≤ |Z| < 2.5σ: bắt đầu bất thường
- |Z| ≥ 2.5σ: tín hiệu mạnh

### Score (0-100)
| Thành phần | Trọng số | Giải thích |
|-----------|---------|-----------|
| Z-Score   | 30%     | |Z|/4 clamped 0-1 |
| Basis     | 20%     | |basis|/1.5% clamped 0-1 |
| Funding   | 25%     | |APR|/150% clamped 0-1 |
| Liquidity | 15%     | placeholder 0.7 |

**Align Bonus:** Nếu funding và basis ngược chiều (cơ hội rõ ràng hơn) → ×1.15; cùng chiều → ×0.70

**Epoch Decay:**
- < 5 phút đến epoch → ×1.20 (funding sắp reset)
- 5-20 phút → ×1.10
- 20-40 phút → ×1.00
- > 40 phút → ×0.85

### Confirmation Window
Chỉ phát tín hiệu khi **3 ticks liên tiếp** đều có |Z| > ngưỡng → lọc nhiễu.

### Cooldown
Sau mỗi alert, hệ thống chờ **2 phút** trước khi alert lại cùng symbol.

---

## 11. Troubleshooting

### MT5 không kết nối
```
[MT5] Lỗi kết nối, thử lại sau 1000ms
```
→ Kiểm tra EA đang chạy, ZMQ endpoint đúng, firewall cho phép port 5555.

### HL giá không cập nhật
```
[HL] WebSocket mất kết nối, thử lại sau 2000ms
```
→ Kiểm tra kết nối internet, Hyperliquid API có thể bị rate-limit tạm thời.

### Không có tín hiệu
- Basis quá nhỏ (< 0.05%) → thị trường đang hiệu quả
- Z-score không đủ ngưỡng (< 2.5σ) → cần chờ độ lệch lớn hơn
- ConfirmationTicks chưa đủ → cần 3 ticks liên tiếp

### Dashboard không load
- Kiểm tra port 5000 chưa bị chiếm: `netstat -an | grep 5000`
- Đổi port trong `appsettings.json`: `"Urls": "http://0.0.0.0:5001"`

### RAM cao (> 150MB)
- Giảm `RollingWindow` từ 100 xuống 50
- Giảm `SnapshotIntervalMs` để drain buffer thường xuyên hơn

### Database lớn
```sql
-- Xoá dữ liệu cũ hơn 7 ngày
DELETE FROM ticks   WHERE timestamp < (unixepoch() - 604800) * 1000;
DELETE FROM signals WHERE timestamp < (unixepoch() - 604800) * 1000;
VACUUM;
```

---

## Thư mục dữ liệu

```
/opt/arb-lite/
├── ArbLite          ← binary
├── appsettings.json ← cấu hình (sửa trực tiếp)
├── arb_data.db      ← SQLite database (tích luỹ theo thời gian)
└── wwwroot/
    └── index.html   ← dashboard UI
```

---

*ArbLite v1.0 — Được tạo cho Exness-Hyperliquid arbitrage monitoring*
