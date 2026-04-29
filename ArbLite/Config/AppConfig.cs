namespace ArbLite.Config;

public class AppConfig
{
    public GeneralConfig General { get; set; } = new();
    public Mt5Config Mt5 { get; set; } = new();
    public HyperliquidConfig Hyperliquid { get; set; } = new();
    public DetectorConfig Detector { get; set; } = new();
    public ScorerConfig Scorer { get; set; } = new();
    public AlerterConfig Alerter { get; set; } = new();
    public StorageConfig Storage { get; set; } = new();
}

public class GeneralConfig
{
    public List<string> MT5_Symbols { get; set; } = new();
    public List<string> HL_Symbols { get; set; } = new();
}

public class Mt5Config
{
    public string ZmqEndpoint { get; set; } = "tcp://127.0.0.1:5555";
    public int StaleTimeoutMs { get; set; } = 3000;
}

public class HyperliquidConfig
{
    public string WsUrl { get; set; } = "wss://api.hyperliquid.xyz/ws";
    public string RestUrl { get; set; } = "https://api.hyperliquid.xyz/info";
    public int FundingPollIntervalMs { get; set; } = 60000;
    public int FundingPollFastMs { get; set; } = 10000;
    public int EpochProximityMinutes { get; set; } = 5;
}

public class DetectorConfig
{
    public double ZScoreThreshold { get; set; } = 2.5;
    public int ConfirmationTicks { get; set; } = 3;
    public int RollingWindow { get; set; } = 100;
    public double FundingAprThreshold { get; set; } = 50.0;
    public double FundingCriticalApr { get; set; } = 100.0;
    public int AlertCooldownMs { get; set; } = 120000;
    public double MinScore { get; set; } = 35.0;
}

public class ScorerConfig
{
    public double WZscore { get; set; } = 0.30;
    public double WBasis { get; set; } = 0.20;
    public double WFunding { get; set; } = 0.25;
    public double WLiquidity { get; set; } = 0.15;
    public double BasisCap { get; set; } = 1.5;
    public double FundingCap { get; set; } = 150.0;
}

public class AlerterConfig
{
    public string TelegramBotToken { get; set; } = "";
    public string TelegramChatId { get; set; } = "";
    public string WebhookUrl { get; set; } = "";
    public int RateLimitMs { get; set; } = 30000;
}

public class StorageConfig
{
    public string DbPath { get; set; } = "arb_data.db";
    public int SnapshotIntervalMs { get; set; } = 300000;
}
