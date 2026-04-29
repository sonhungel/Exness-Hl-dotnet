namespace ArbLite.Models;

public record PriceTick(
    string Symbol,
    string Source,
    double Bid,
    double Ask,
    double Mid,
    long ReceivedAt);

public record FundingRate(
    string Symbol,
    double Rate8h,
    double Apr,
    long NextFundingTime,
    long UpdatedAt);

public record ArbSnapshot(
    string Symbol,
    double Mt5Mid,
    double HlMid,
    double BasisPct,
    double ZScore,
    long SpreadAgeMs,
    long Timestamp);

public record ArbSignal(
    string Symbol,
    double Score,
    string Tier,
    double BasisPct,
    double ZScore,
    double FundingApr,
    double AlignBonus,
    double EpochDecay,
    string Action,
    Dictionary<string, double> Components,
    long Timestamp);
