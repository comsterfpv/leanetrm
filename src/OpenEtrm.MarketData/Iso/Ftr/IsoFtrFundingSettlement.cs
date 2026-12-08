using System.Collections.Immutable;
using System.Text.RegularExpressions;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.MarketData.Iso.Ftr;

public sealed record IsoFtrAccountHourTradeTarget
{
    public Guid TradeId { get; }
    public Guid BindingId { get; }
    public Guid SourceNodeId { get; }
    public Guid SinkNodeId { get; }
    public ExactDecimal MwQuantity { get; }
    public ExactUnitPrice UnitHourlyPayoff { get; }
    public ExactMoney TargetAllocation { get; }

    public IsoFtrAccountHourTradeTarget(
        Guid tradeId,
        Guid bindingId,
        Guid sourceNodeId,
        Guid sinkNodeId,
        ExactDecimal mwQuantity,
        ExactUnitPrice unitHourlyPayoff)
    {
        if (tradeId == Guid.Empty || bindingId == Guid.Empty || sourceNodeId == Guid.Empty || sinkNodeId == Guid.Empty || sourceNodeId == sinkNodeId)
            throw new MarketDataException("iso_ftr_funding", "Supply exact trade, binding, and distinct source/sink node identities.");
        if (mwQuantity.CompareTo(default) <= 0)
            throw new MarketDataException("iso_ftr_funding", "Primary participant-hour funding aggregation accepts only strictly positive MW positions.");
        ArgumentNullException.ThrowIfNull(unitHourlyPayoff);
        TradeId = tradeId;
        BindingId = bindingId;
        SourceNodeId = sourceNodeId;
        SinkNodeId = sinkNodeId;
        MwQuantity = mwQuantity;
        UnitHourlyPayoff = unitHourlyPayoff;
        TargetAllocation = unitHourlyPayoff.ExactTimes(new Quantity(mwQuantity, unitHourlyPayoff.Unit.Quantity));
    }
}

public sealed record IsoFtrAccountHourSettlement(
    Guid IsoAccountId,
    string IsoMarketCode,
    DateTimeOffset HourStartUtc,
    DateTimeOffset HourEndUtc,
    ReferenceKey Currency,
    ExactRatio HourlyFundingRatio,
    ExactMoney GrossPositiveTargets,
    ExactMoney GrossNegativeTargets,
    ExactMoney NetTarget,
    ExactMoney FundedAmount,
    ExactMoney FundingShortfall,
    ImmutableArray<IsoFtrAccountHourTradeTarget> TradeTargets)
{
    public static IsoFtrAccountHourSettlement Calculate(
        Guid isoAccountId,
        string isoMarketCode,
        DateTimeOffset hourStartUtc,
        DateTimeOffset hourEndUtc,
        ReferenceKey currency,
        ExactRatio hourlyFundingRatio,
        IReadOnlyList<IsoFtrAccountHourTradeTarget> tradeTargets)
    {
        if (isoAccountId == Guid.Empty || string.IsNullOrWhiteSpace(isoMarketCode))
            throw new MarketDataException("iso_ftr_funding", "Supply an exact ISO participant account and market code.");
        if (!TradingInstant.IsSupported(hourStartUtc) || !TradingInstant.IsSupported(hourEndUtc) || hourEndUtc - hourStartUtc != TimeSpan.FromHours(1))
            throw new MarketDataException("iso_ftr_funding", "Account-hour funding determination requires an exact 1-hour UTC window.");
        if (hourlyFundingRatio is null || hourlyFundingRatio.Numerator < 0 || hourlyFundingRatio.Denominator <= 0 || hourlyFundingRatio.Numerator > hourlyFundingRatio.Denominator)
            throw new MarketDataException("iso_ftr_funding_ratio", "Hourly congestion funding ratio must be a rational value in [0, 1].");
        if (tradeTargets is null || tradeTargets.Count == 0)
            throw new MarketDataException("iso_ftr_funding", "Supply at least one active primary FTR target for account-hour funding.");

        var zero = ExactMoney.Zero(currency);
        var grossPositive = zero;
        var grossNegative = zero;
        var net = zero;
        var seenBindings = new HashSet<Guid>();

        foreach (var target in tradeTargets)
        {
            if (target is null || target.TargetAllocation.Currency != currency)
                throw new MarketDataException("iso_ftr_funding", "All trade targets in an account-hour must share the account currency.");
            if (!seenBindings.Add(target.BindingId))
                throw new MarketDataException("iso_ftr_funding", "Duplicate FTR trade binding in the same account-hour determination.");

            if (target.TargetAllocation.Ratio.Numerator > 0)
                grossPositive = grossPositive.Add(target.TargetAllocation);
            else if (target.TargetAllocation.Ratio.Numerator < 0)
                grossNegative = grossNegative.Add(target.TargetAllocation);
            net = net.Add(target.TargetAllocation);
        }

        // Native PJM Manual 28 §8.4.3 / ISO congestion revenue adequacy:
        // Net all paths in (ParticipantAccount, OperatingHour) first; apply hourly funding ratio strictly when NetTarget > 0;
        // net counterflow account-hours (NetTarget <= 0) are billed at 100% with zero funding shortfall.
        ExactMoney funded;
        ExactMoney shortfall;
        if (net.Ratio.Numerator > 0)
        {
            funded = net.Scale(hourlyFundingRatio);
            shortfall = funded.Subtract(net);
        }
        else
        {
            funded = net;
            shortfall = zero;
        }

        return new IsoFtrAccountHourSettlement(
            isoAccountId, isoMarketCode, hourStartUtc, hourEndUtc, currency, hourlyFundingRatio,
            grossPositive, grossNegative, net, funded, shortfall, [..tradeTargets]);
    }
}

public sealed record IsoFtrTradeShortfallAttribution(
    Guid TradeId,
    Guid BindingId,
    ExactMoney TargetAllocation,
    ExactMoney AttributedShortfall,
    IsoFtrFundingAttributionPolicy Policy);

public static class IsoFtrFundingAttribution
{
    public static ImmutableArray<IsoFtrTradeShortfallAttribution> AttributeShortfall(
        IsoFtrAccountHourSettlement settlement,
        IsoFtrFundingAttributionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(settlement);
        if (policy != IsoFtrFundingAttributionPolicy.ProRataPositiveTargets)
            throw new MarketDataException("iso_ftr_funding_attribution", "Unsupported shortfall attribution policy.");

        var zero = ExactMoney.Zero(settlement.Currency);
        var results = ImmutableArray.CreateBuilder<IsoFtrTradeShortfallAttribution>(settlement.TradeTargets.Length);
        if (settlement.FundingShortfall.Ratio.Numerator == 0 || settlement.GrossPositiveTargets.Ratio.Numerator <= 0)
        {
            foreach (var t in settlement.TradeTargets)
                results.Add(new IsoFtrTradeShortfallAttribution(t.TradeId, t.BindingId, t.TargetAllocation, zero, policy));
            return results.ToImmutable();
        }

        // Exact rational pro-rata over positive-target trades: sum(attributed) == settlement.FundingShortfall identically.
        var posNum = settlement.GrossPositiveTargets.Ratio.Numerator;
        var posDen = settlement.GrossPositiveTargets.Ratio.Denominator;
        foreach (var t in settlement.TradeTargets)
        {
            if (t.TargetAllocation.Ratio.Numerator <= 0)
            {
                results.Add(new IsoFtrTradeShortfallAttribution(t.TradeId, t.BindingId, t.TargetAllocation, zero, policy));
                continue;
            }
            var share = new ExactRatio(
                t.TargetAllocation.Ratio.Numerator * posDen,
                t.TargetAllocation.Ratio.Denominator * posNum);
            var attributed = settlement.FundingShortfall.Scale(share);
            results.Add(new IsoFtrTradeShortfallAttribution(t.TradeId, t.BindingId, t.TargetAllocation, attributed, policy));
        }
        return results.ToImmutable();
    }
}

public static class IsoFtrSecondaryEntitlementSettlement
{
    public static ExactMoney CalculateHour(
        ExactDecimal signedMwQuantity,
        IsoFtrEntitlementSettlementBasis settlementBasis,
        ExactUnitPrice unitHourlyPayoff,
        ExactUnitPrice? pinnedEntitlementFundedPerMw)
    {
        if (signedMwQuantity == default)
            throw new MarketDataException("iso_ftr_secondary_settlement", "Secondary FTR entitlement quantity must be non-zero.");
        ArgumentNullException.ThrowIfNull(unitHourlyPayoff);

        return settlementBasis switch
        {
            IsoFtrEntitlementSettlementBasis.GrossTargetAllocation =>
                unitHourlyPayoff.ExactTimes(new Quantity(signedMwQuantity, unitHourlyPayoff.Unit.Quantity)),
            IsoFtrEntitlementSettlementBasis.IsoFundedPassthrough =>
                (pinnedEntitlementFundedPerMw ?? throw new MarketDataException("iso_ftr_passthrough_pin",
                    "ISO funded passthrough settlement requires the pinned primary entitlement's realized funded amount per MW."))
                .ExactTimes(new Quantity(signedMwQuantity, pinnedEntitlementFundedPerMw.Unit.Quantity)),
            _ => throw new MarketDataException("iso_ftr_settlement_basis", "Unsupported secondary entitlement settlement basis.")
        };
    }
}

public sealed record IsoFtrPeriodExcessAllocation
{
    private static readonly Regex Sha256Pattern = new(@"^[0-9a-f]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public Guid Id { get; }
    public Guid IsoAccountId { get; }
    public string IsoMarketCode { get; }
    public DateOnly PeriodFrom { get; }
    public DateOnly PeriodTo { get; }
    public IsoFtrExcessAllocationKind AllocationKind { get; }
    public ExactMoney Amount { get; }
    public int RevisionNumber { get; }
    public string ProvenanceKind { get; }
    public string DocumentSha256 { get; }

    public IsoFtrPeriodExcessAllocation(
        Guid id,
        Guid isoAccountId,
        string isoMarketCode,
        DateOnly periodFrom,
        DateOnly periodTo,
        IsoFtrExcessAllocationKind allocationKind,
        ExactMoney amount,
        int revisionNumber,
        string provenanceKind,
        string documentSha256)
    {
        if (id == Guid.Empty || isoAccountId == Guid.Empty || string.IsNullOrWhiteSpace(isoMarketCode))
            throw new MarketDataException("iso_ftr_excess_allocation", "Supply exact excess allocation, ISO account, and market identities.");
        if (periodTo <= periodFrom || periodFrom.Year < 2000 || periodTo.Year > 2100)
            throw new MarketDataException("iso_ftr_excess_allocation", "Excess allocation period must be ordered within 2000–2100.");
        if (!Enum.IsDefined(allocationKind) || amount is null || revisionNumber < 1)
            throw new MarketDataException("iso_ftr_excess_allocation", "Supply supported allocation kind, exact amount, and positive revision.");
        if (provenanceKind is not ("OfficialIsoApi" or "OperatorRetainedFile" or "SyntheticFixture"))
            throw new MarketDataException("iso_ftr_excess_allocation", "Supply an explicit supported provenance kind.");
        if (string.IsNullOrWhiteSpace(documentSha256) || !Sha256Pattern.IsMatch(documentSha256))
            throw new MarketDataException("iso_ftr_excess_allocation", "Supply a 64-character lowercase SHA-256 document digest.");

        Id = id;
        IsoAccountId = isoAccountId;
        IsoMarketCode = isoMarketCode;
        PeriodFrom = periodFrom;
        PeriodTo = periodTo;
        AllocationKind = allocationKind;
        Amount = amount;
        RevisionNumber = revisionNumber;
        ProvenanceKind = provenanceKind;
        DocumentSha256 = documentSha256;
    }
}

public sealed record IsoFtrPeriodFundingSummary(
    Guid IsoAccountId,
    string IsoMarketCode,
    ReferenceKey Currency,
    int SettledHoursCount,
    ExactMoney TotalNetTargets,
    ExactMoney TotalHourlyShortfalls,
    ExactMoney TotalHourlyFunded,
    ExactMoney TotalPeriodExcessAllocations,
    ExactMoney NetPeriodFundedCash)
{
    public static IsoFtrPeriodFundingSummary Summarize(
        Guid isoAccountId,
        string isoMarketCode,
        ReferenceKey currency,
        IReadOnlyList<IsoFtrAccountHourSettlement> hourlyDeterminations,
        IReadOnlyList<IsoFtrPeriodExcessAllocation> excessAllocations)
    {
        ArgumentNullException.ThrowIfNull(hourlyDeterminations);
        ArgumentNullException.ThrowIfNull(excessAllocations);
        var zero = ExactMoney.Zero(currency);
        var targets = zero;
        var shortfalls = zero;
        var funded = zero;
        var seenHours = new HashSet<DateTimeOffset>();

        foreach (var h in hourlyDeterminations)
        {
            if (h.IsoAccountId != isoAccountId || h.IsoMarketCode != isoMarketCode || h.Currency != currency)
                throw new MarketDataException("iso_ftr_funding", "Hourly determinations must belong to the exact account, market, and currency.");
            if (!seenHours.Add(h.HourStartUtc))
                throw new MarketDataException("iso_ftr_funding", "Duplicate account-hour determination in period summary.");
            targets = targets.Add(h.NetTarget);
            shortfalls = shortfalls.Add(h.FundingShortfall);
            funded = funded.Add(h.FundedAmount);
        }

        var excess = zero;
        foreach (var e in excessAllocations)
        {
            if (e.IsoAccountId != isoAccountId || e.IsoMarketCode != isoMarketCode || e.Amount.Currency != currency)
                throw new MarketDataException("iso_ftr_excess_allocation", "Period excess allocations must belong to the exact account, market, and currency.");
            excess = excess.Add(e.Amount);
        }

        return new IsoFtrPeriodFundingSummary(
            isoAccountId, isoMarketCode, currency, hourlyDeterminations.Count,
            targets, shortfalls, funded, excess, funded.Add(excess));
    }
}
