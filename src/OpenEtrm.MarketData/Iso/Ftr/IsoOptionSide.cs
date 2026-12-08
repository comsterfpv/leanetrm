using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using OpenEtrm.MarketData.Options;
using OpenEtrm.MarketData.Power;
using OpenEtrm.MarketData.Risk;
using OpenEtrm.MarketData.Trading;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.MarketData.Iso.Ftr;

public sealed record IsoErcotRnOptionHourReceipt(
    ExactMoney Target,
    ExactMoney DeratingAmount,
    ExactMoney HedgeValue,
    ExactMoney DeratingAdjustment,
    ExactMoney HolderReceipt);

public static class IsoErcotRnOptionSettlement
{
    public const string PolicyVersion = "ercot_rn_ptp_option_derated_v1";

    // ERCOT Nodal Protocols §7.9.1.2:
    // For positive Target = Q * max(0, A_sink - A_source):
    //   HolderReceipt = max(Target - DeratingAmount, min(Target, HedgeValue))
    //   DeratingAdjustment = HolderReceipt - Target (<= 0)
    public static IsoErcotRnOptionHourReceipt CalculateHour(
        ExactMoney target,
        ExactMoney deratingAmount,
        ExactMoney hedgeValue)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(deratingAmount);
        ArgumentNullException.ThrowIfNull(hedgeValue);

        if (target.Currency != deratingAmount.Currency || target.Currency != hedgeValue.Currency)
            throw new MarketDataException("ercot_rn_option_determinants",
                "ERCOT Resource-Node option target, derating amount, and hedge value must share one currency.");
        if (target.Ratio.Numerator < 0)
            throw new MarketDataException("ercot_rn_option_determinants",
                "ERCOT Resource-Node option target allocation cannot be negative.");
        if (deratingAmount.Ratio.Numerator < 0 || hedgeValue.Ratio.Numerator < 0)
            throw new MarketDataException("ercot_rn_option_determinants",
                "ERCOT Resource-Node derating amount and hedge value billing determinants must be nonnegative.");

        var zero = ExactMoney.Zero(target.Currency);
        if (target.Ratio.Numerator == 0)
            return new(zero, deratingAmount, hedgeValue, zero, zero);

        var flooredByDerating = target.Subtract(deratingAmount);
        var cappedByHedge = target.Ratio.CompareTo(hedgeValue.Ratio) <= 0 ? target : hedgeValue;
        var holderReceipt = flooredByDerating.Ratio.CompareTo(cappedByHedge.Ratio) >= 0
            ? flooredByDerating
            : cappedByHedge;
        if (holderReceipt.Ratio.Numerator < 0)
            holderReceipt = zero;
        var adjustment = holderReceipt.Subtract(target);
        return new(target, deratingAmount, hedgeValue, adjustment, holderReceipt);
    }
}

[EconomicDefinition("iso_ftr_option_period_term_v1")]
public sealed record IsoOptionPeriodTerm
{
    [IdentityField] public DateOnly DeliveryFrom { get; }
    [IdentityField] public DateOnly DeliveryTo { get; }
    [IdentityField] public DateTimeOffset PaymentAt { get; }
    [IdentityField] public CurveRequest? PathForwardCurve { get; }
    [IdentityField] public CurveRequest? SinkForwardCurve { get; }
    [IdentityField] public CurveRequest? SourceForwardCurve { get; }
    [IdentityField] public ExactDecimal? PathSpreadNormalVol { get; }
    [IdentityField] public ExactDecimal? SinkNormalVol { get; }
    [IdentityField] public ExactDecimal? SourceNormalVol { get; }
    [IdentityField] public ExactDecimal? NodalCorrelation { get; }

    public IsoOptionPeriodTerm(
        DateOnly deliveryFrom,
        DateOnly deliveryTo,
        DateTimeOffset paymentAt,
        CurveRequest? pathForwardCurve = null,
        CurveRequest? sinkForwardCurve = null,
        CurveRequest? sourceForwardCurve = null,
        ExactDecimal? pathSpreadNormalVol = null,
        ExactDecimal? sinkNormalVol = null,
        ExactDecimal? sourceNormalVol = null,
        ExactDecimal? nodalCorrelation = null)
    {
        if (deliveryTo <= deliveryFrom || deliveryFrom.Year < 2000 || deliveryTo.Year > 2100)
            throw new MarketDataException("iso_ftr_period", "FTR option settlement periods must be ordered within 2000–2100.");
        if (!TradingInstant.IsSupported(paymentAt))
            throw new MarketDataException("iso_ftr_period", "Supply an explicit supported UTC payment date.");
        if (pathSpreadNormalVol is { } pv && pv.CompareTo(default) < 0)
            throw new MarketDataException("bachelier_inputs", "Path spread normal volatility must be nonnegative.");
        if (sinkNormalVol is { } skv && skv.CompareTo(default) < 0)
            throw new MarketDataException("bachelier_inputs", "Sink normal volatility must be nonnegative.");
        if (sourceNormalVol is { } srv && srv.CompareTo(default) < 0)
            throw new MarketDataException("bachelier_inputs", "Source normal volatility must be nonnegative.");
        if (nodalCorrelation is { } corr &&
            (corr.CompareTo(ExactDecimal.Parse("-1")) < 0 || corr.CompareTo(ExactDecimal.Parse("1")) > 0))
            throw new MarketDataException("bachelier_inputs", "Nodal correlation must lie within [-1, 1].");

        DeliveryFrom = deliveryFrom;
        DeliveryTo = deliveryTo;
        PaymentAt = paymentAt;
        PathForwardCurve = pathForwardCurve;
        SinkForwardCurve = sinkForwardCurve;
        SourceForwardCurve = sourceForwardCurve;
        PathSpreadNormalVol = pathSpreadNormalVol;
        SinkNormalVol = sinkNormalVol;
        SourceNormalVol = sourceNormalVol;
        NodalCorrelation = nodalCorrelation;
    }
}

[EconomicDefinition("iso_option_hour_billing_determinant_v1")]
public sealed record IsoOptionHourBillingDeterminant
{
    [IdentityField] public Guid DeterminantId { get; }
    [IdentityField] public DateTimeOffset HourStartUtc { get; }
    [IdentityField] public ExactMoney DeratingAmountPerMw { get; }
    [IdentityField] public ExactMoney HedgeValuePerMw { get; }
    [IdentityField] public DateTimeOffset KnownAt { get; }

    public IsoOptionHourBillingDeterminant(
        Guid determinantId,
        DateTimeOffset hourStartUtc,
        ExactMoney deratingAmountPerMw,
        ExactMoney hedgeValuePerMw,
        DateTimeOffset knownAt)
    {
        ArgumentNullException.ThrowIfNull(deratingAmountPerMw);
        ArgumentNullException.ThrowIfNull(hedgeValuePerMw);
        if (determinantId == Guid.Empty || !TradingInstant.IsSupported(hourStartUtc) || !TradingInstant.IsSupported(knownAt))
            throw new MarketDataException("ercot_rn_option_determinants",
                "ERCOT Resource-Node option billing determinants require an exact identity, operating hour UTC start, and knowledge timestamp.");
        if (deratingAmountPerMw.Currency != hedgeValuePerMw.Currency)
            throw new MarketDataException("ercot_rn_option_determinants",
                "ERCOT Resource-Node derating amount and hedge value determinants must share one currency.");
        if (deratingAmountPerMw.Ratio.Numerator < 0 || hedgeValuePerMw.Ratio.Numerator < 0)
            throw new MarketDataException("ercot_rn_option_determinants",
                "ERCOT Resource-Node derating amount and hedge value determinants must be nonnegative.");

        DeterminantId = determinantId;
        HourStartUtc = hourStartUtc;
        DeratingAmountPerMw = deratingAmountPerMw;
        HedgeValuePerMw = hedgeValuePerMw;
        KnownAt = knownAt;
    }
}

[EconomicDefinition("iso_ftr_option_mta_mark_v1")]
public sealed record IsoFtrOptionMtaMark
{
    [IdentityField] public Guid AuctionId { get; }
    [IdentityField] public Guid MarkId { get; }
    [IdentityField] public Guid SourceNodeId { get; }
    [IdentityField] public Guid SinkNodeId { get; }
    [IdentityField] public string TouClassCode { get; }
    [IdentityField] public IsoPriceUnitBasis PriceUnitBasis { get; }
    [IdentityField] public ExactDecimal RawClearingPrice { get; }
    [IdentityField] public ExactUnitPrice NormalizedHourlyRate { get; }
    [IdentityField] public string DocumentSha256 { get; }

    private IsoFtrOptionMtaMark(
        Guid auctionId,
        Guid markId,
        Guid sourceNodeId,
        Guid sinkNodeId,
        string touClassCode,
        IsoPriceUnitBasis priceUnitBasis,
        ExactDecimal rawClearingPrice,
        ExactUnitPrice normalizedHourlyRate,
        string documentSha256)
    {
        AuctionId = auctionId;
        MarkId = markId;
        SourceNodeId = sourceNodeId;
        SinkNodeId = sinkNodeId;
        TouClassCode = touClassCode;
        PriceUnitBasis = priceUnitBasis;
        RawClearingPrice = rawClearingPrice;
        NormalizedHourlyRate = normalizedHourlyRate;
        DocumentSha256 = documentSha256;
    }

    public static IsoFtrOptionMtaMark Create(
        IsoMarketContract market,
        IsoAuctionClearingPrice mark,
        IsoAuctionDefinition auction,
        PowerClock clock,
        TimeOfUse touMask,
        DateOnly[] holidays,
        PriceUnit energyPriceUnit)
    {
        ArgumentNullException.ThrowIfNull(mark);
        if (mark.RightType != IsoRightType.Option || mark.SourceNodeId is null || mark.SinkNodeId is null)
            throw new MarketDataException("iso_ftr_mta_mark",
                "Option MTA valuation requires an explicit option path clearing price with source and sink nodes.");
        if (mark.ClearingPrice.CompareTo(default) < 0)
            throw new MarketDataException("iso_ftr_mta_mark",
                "Option clearing price must be nonnegative.");
        var normalized = IsoAuctionMarkNormalizer.NormalizeToHourlyRate(
            market, mark, auction, clock, touMask, holidays, energyPriceUnit);
        return new IsoFtrOptionMtaMark(
            auction.Id, mark.Id, mark.SourceNodeId.Value, mark.SinkNodeId.Value,
            mark.TouClassCode, mark.PriceUnitBasis, mark.ClearingPrice, normalized, mark.DocumentSha256);
    }
}

[EconomicDefinition("iso_ftr_option_period_mta_mark_v1")]
public sealed record IsoFtrOptionPeriodMtaMark(
    [property: IdentityField] DateOnly DeliveryFrom,
    [property: IdentityField] DateOnly DeliveryTo,
    [property: IdentityField] IsoFtrOptionMtaMark Mark);

[EconomicDefinition("iso_ftr_option_market_binding_v1")]
public sealed record IsoFtrOptionMarketBinding
{
    [IdentityField] public ImmutableArray<IsoFtrIntervalActualBinding> SourceActuals { get; }
    [IdentityField] public ImmutableArray<IsoFtrIntervalActualBinding> SinkActuals { get; }
    [IdentityField] public ImmutableArray<IsoFtrOptionPeriodMtaMark> MtaMarks { get; }
    [IdentityField] public ImmutableArray<IsoOptionHourBillingDeterminant> BillingDeterminants { get; }

    public IsoFtrOptionMarketBinding(
        ImmutableArray<IsoFtrIntervalActualBinding> sourceActuals,
        ImmutableArray<IsoFtrIntervalActualBinding> sinkActuals,
        ImmutableArray<IsoFtrOptionPeriodMtaMark> mtaMarks,
        ImmutableArray<IsoOptionHourBillingDeterminant> billingDeterminants)
    {
        if (sourceActuals.IsDefault || sinkActuals.IsDefault || mtaMarks.IsDefault || billingDeterminants.IsDefault ||
            sourceActuals.Any(a => a is null) || sinkActuals.Any(a => a is null) ||
            mtaMarks.Any(m => m is null || m.Mark is null) || billingDeterminants.Any(d => d is null))
            throw new MarketDataException("iso_ftr_market_binding",
                "Supply explicit non-null actual, option MTA, and billing-determinant binding collections.");

        SourceActuals = [..sourceActuals.OrderBy(a => a.Start)];
        SinkActuals = [..sinkActuals.OrderBy(a => a.Start)];
        MtaMarks = [..mtaMarks.OrderBy(m => m.DeliveryFrom).ThenBy(m => m.DeliveryTo)];
        BillingDeterminants = [..billingDeterminants.OrderBy(d => d.HourStartUtc)];
    }

    public bool Equals(IsoFtrOptionMarketBinding? other) =>
        other is not null &&
        SourceActuals.SequenceEqual(other.SourceActuals) &&
        SinkActuals.SequenceEqual(other.SinkActuals) &&
        MtaMarks.SequenceEqual(other.MtaMarks) &&
        BillingDeterminants.SequenceEqual(other.BillingDeterminants);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var a in SourceActuals) hash.Add(a);
        foreach (var a in SinkActuals) hash.Add(a);
        foreach (var m in MtaMarks) hash.Add(m);
        foreach (var d in BillingDeterminants) hash.Add(d);
        return hash.ToHashCode();
    }
}

internal sealed record IsoOptionPeriodPlan(
    int Ordinal,
    IsoOptionPeriodTerm Term,
    ImmutableArray<PowerInterval> Hours,
    ImmutableArray<DeliveryInterval> DeliveryIntervals,
    ScheduleRow Row);

public sealed record IsoOptionSideSchedule : SideSchedule
{
    internal ImmutableArray<IsoOptionPeriodPlan> Plans { get; }
    private readonly Func<SideValuationContext, SideValuation> evaluator;
    private readonly Func<MarketSnapshot, ImmutableArray<CurveRequest>> dependenciesAt;
    private readonly ImmutableArray<CurveRequest> dependencies;

    public override ImmutableArray<CurveRequest> Dependencies => dependencies;
    public override IReadOnlyList<ScheduleRow> Rows { get; }
    public int TotalEligibleHours => Plans.Sum(p => p.Hours.Length);

    internal IsoOptionSideSchedule(
        Guid sideId,
        ReferenceKey currency,
        Quantity unitQuantity,
        string implementation,
        ImmutableArray<IsoOptionPeriodPlan> plans,
        ImmutableArray<CurveRequest> dependencies,
        Func<MarketSnapshot, ImmutableArray<CurveRequest>> dependenciesAt,
        Func<SideValuationContext, SideValuation> evaluator)
        : base(sideId, currency, unitQuantity, implementation)
    {
        Plans = plans;
        this.dependencies = dependencies;
        this.dependenciesAt = dependenciesAt;
        this.evaluator = evaluator;
        Rows = [..plans.Select(p => p.Row)];
    }

    public override ImmutableArray<CurveRequest> DependenciesAt(MarketSnapshot snapshot) => dependenciesAt(snapshot);
    public override SideValuation Evaluate(SideValuationContext context) => evaluator(context);
}

public sealed record IsoOptionSideValuation : SideValuation
{
    public ImmutableArray<ScheduleRowValue> Rows { get; }
    public int SettledHours { get; }
    public int UnsettledHours { get; }
    public int TotalHours => SettledHours + UnsettledHours;
    public ExactMoney TotalDeratingAdjustment { get; }

    internal IsoOptionSideValuation(
        IsoOptionSideSchedule schedule,
        SideValuationContext context,
        ImmutableArray<ScheduleRowValue> rows,
        int settledHours,
        int unsettledHours,
        ExactMoney totalDeratingAdjustment)
        : base(schedule, context, rows.Select(r => r.RequirePresentValue()).Aggregate((a, b) => a.Add(b)))
    {
        Rows = rows;
        SettledHours = settledHours;
        UnsettledHours = unsettledHours;
        TotalDeratingAdjustment = totalDeratingAdjustment;
    }

    public override SideScheduleSnapshot InspectSchedule(string manifest, ExactDecimal scale, SignedRatio coefficient, Func<DateOnly, DateTimeOffset> boundary) =>
        SideScheduleSnapshot.FromRows(this, Rows, manifest, scale, coefficient, boundary);
}

[EconomicDefinition("iso_path_congestion_option_side_v1")]
public sealed record IsoPathCongestionOptionSide : Side
{
    public const string Implementation = "iso_path_congestion_option_side_v1";
    private static readonly ExactDecimal One = ExactDecimal.Parse("1");
    private static readonly ExactDecimal MinusOne = ExactDecimal.Parse("-1");
    private static readonly LatticeDecimal ZeroLattice = LatticeDecimal.Parse("0");
    private static readonly LatticeDecimal OneLattice = LatticeDecimal.Parse("1");
    private static readonly ConditionalWeakTable<IsoPathCongestionOptionSide, IsoOptionSideSchedule> ScheduleCache = new();

    [IdentityField] public ReferenceKey IsoMarketKey { get; }
    [IdentityField] public string IsoMarketCode { get; }
    [IdentityField] public Guid SourceNodeId { get; }
    [IdentityField] public Guid SinkNodeId { get; }
    [IdentityField] public string? SinkSettlementPointType { get; }
    [IdentityField] public IsoFtrSettlementMeasure SettlementMeasure { get; }
    [IdentityField] public int CongestionPayoffSign { get; }
    [IdentityField] public string TouClassCode { get; }
    [IdentityField] public IsoFtrTouGridTerm TouGrid { get; }
    [IdentityField] public DateOnly DeliveryFrom { get; }
    [IdentityField] public DateOnly DeliveryTo { get; }
    [IdentityField] public int IntervalMinutes => TouGrid.IntervalMinutes;
    [IdentityField] public ReferenceKey Currency { get; }
    [IdentityField] public ReferenceKey PowerQuantity { get; }
    [IdentityField] public ReferenceKey EnergyQuantity { get; }
    [IdentityField] public IsoFtrOptionValuationPolicy OptionValuationPolicy { get; }
    [IdentityField] public IsoFtrOptionSettlementPolicy OptionSettlementPolicy { get; }
    [IdentityField] public IsoFtrVolatilityInputMode? VolatilityInputMode { get; }
    [IdentityField] public IsoFtrActualRuleTerm ActualRule { get; }
    [IdentityField] public ImmutableArray<IsoOptionPeriodTerm> Periods { get; }

    public Quantity UnitQuantity { get; }
    public PriceUnit EnergyPriceUnit { get; }
    public PowerClock Clock { get; }
    public IsoFtrOptionMarketBinding? MarketBinding { get; }

    public override DefinitionIdentity? PricingBindingIdentity =>
        MarketBinding is null ? null : DefinitionIdentity.For(MarketBinding);

    public override ImmutableArray<CurveRequest> Dependencies =>
        CollectDeclaredCurves(Periods, OptionValuationPolicy, VolatilityInputMode);

    public IsoPathCongestionOptionSide(
        Guid id,
        IsoMarketContract market,
        Guid sourceNodeId,
        Guid sinkNodeId,
        string? sinkSettlementPointType,
        string touClassCode,
        IsoFtrTouGridTerm touGrid,
        PowerClock clock,
        IsoFtrOptionValuationPolicy optionValuationPolicy,
        IsoFtrOptionSettlementPolicy optionSettlementPolicy,
        IsoFtrVolatilityInputMode? volatilityInputMode,
        IsoFtrActualRuleTerm actualRule,
        ImmutableArray<IsoOptionPeriodTerm> periods,
        SideCalendarPolicy calendarPolicy,
        IsoFtrOptionMarketBinding? marketBinding = null)
        : base(id, calendarPolicy)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(touGrid);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(actualRule);

        if (!market.FtrSupportsOptions)
            throw new MarketDataException("iso_ftr_options_unsupported",
                $"ISO market '{market.Name}' does not admit FTR/CRR option rights.");
        if (sourceNodeId == Guid.Empty || sinkNodeId == Guid.Empty || sourceNodeId == sinkNodeId)
            throw new MarketDataException("iso_ftr_path",
                "FTR/CRR option source and sink nodes must be distinct non-empty identities.");
        if (string.IsNullOrWhiteSpace(touClassCode) || touClassCode.Length > 64)
            throw new MarketDataException("iso_ftr_side", "Supply an explicit ISO TOU class code.");
        if (market.DaSettlementMinutes != 60)
            throw new MarketDataException("iso_ftr_side", "ISO FTR/CRR option sides require a 60-minute day-ahead contract.");
        if (clock.Fingerprint != touGrid.ClockFingerprint)
            throw new MarketDataException("iso_ftr_clock", "Market clock must match the pinned TOU grid fingerprint.");
        _ = actualRule.ToIntervalActualRule(clock);

        ValidateMarketAndSettlementPolicy(market, sinkSettlementPointType, optionSettlementPolicy);
        ValidateOptionPeriods(periods, optionValuationPolicy, volatilityInputMode);

        IsoMarketKey = new ReferenceKey(market.Reference, market.Code);
        IsoMarketCode = market.Code;
        SourceNodeId = sourceNodeId;
        SinkNodeId = sinkNodeId;
        SinkSettlementPointType = sinkSettlementPointType;
        SettlementMeasure = market.FtrSettlementMeasure;
        CongestionPayoffSign = market.CongestionPayoffSign;
        TouClassCode = touClassCode;
        TouGrid = touGrid;
        DeliveryFrom = periods[0].DeliveryFrom;
        DeliveryTo = periods[^1].DeliveryTo;
        Currency = market.Currency;
        PowerQuantity = market.PowerQuantity;
        EnergyQuantity = market.EnergyQuantity;
        OptionValuationPolicy = optionValuationPolicy;
        OptionSettlementPolicy = optionSettlementPolicy;
        VolatilityInputMode = volatilityInputMode;
        ActualRule = actualRule;
        Periods = periods;
        UnitQuantity = new Quantity(One, PowerQuantity);
        EnergyPriceUnit = new PriceUnit(Currency, EnergyQuantity, One);
        Clock = clock;
        MarketBinding = marketBinding;

        if (marketBinding is not null)
        {
            foreach (var mta in marketBinding.MtaMarks)
            {
                if (mta.Mark.SourceNodeId != sourceNodeId || mta.Mark.SinkNodeId != sinkNodeId ||
                    mta.Mark.NormalizedHourlyRate.Unit != EnergyPriceUnit)
                    throw new MarketDataException("iso_ftr_mta_mark",
                        "Option MTA mark must match the Side's exact source/sink path and market energy price unit.");
            }
            foreach (var actual in marketBinding.SourceActuals.Concat(marketBinding.SinkActuals))
            {
                if (actual.Price.Unit != EnergyPriceUnit)
                    throw new MarketDataException("iso_ftr_actual",
                        "Captured DA actual prices must match the ISO market's exact currency and energy price unit.");
            }
            foreach (var det in marketBinding.BillingDeterminants)
            {
                if (det.DeratingAmountPerMw.Currency != Currency || det.HedgeValuePerMw.Currency != Currency)
                    throw new MarketDataException("ercot_rn_option_determinants",
                        "ERCOT Resource-Node billing determinants must match the ISO market currency.");
            }
        }
    }

    public static void ValidateMarketAndSettlementPolicy(
        IsoMarketContract market,
        string? sinkSettlementPointType,
        IsoFtrOptionSettlementPolicy settlementPolicy)
    {
        if (!market.FtrSupportsOptions)
            throw new MarketDataException("iso_ftr_options_unsupported",
                $"ISO market '{market.Name}' does not admit FTR/CRR option rights.");
        if (!Enum.IsDefined(settlementPolicy))
            throw new MarketDataException("iso_ftr_option_settlement_policy",
                "Choose a supported FTR/CRR option settlement policy.");

        if (string.Equals(market.Code, "ercot", StringComparison.OrdinalIgnoreCase))
        {
            if (settlementPolicy == IsoFtrOptionSettlementPolicy.StandardDaSpreadOption)
                throw new MarketDataException("iso_ftr_option_settlement_policy",
                    "ERCOT CRR PTP Options must explicitly select ercot_crr_option_hub_lz_v1 (for Hubs/Load Zones) or ercot_rn_ptp_option_derated_v1 (for Resource Nodes).");
            if (settlementPolicy == IsoFtrOptionSettlementPolicy.ErcotCrrOptionHubLz)
            {
                if (IsoErcotSettlementPoints.IsResourceNode(sinkSettlementPointType))
                    throw new MarketDataException("ercot_resource_node_option_derating_unsupported",
                        "ERCOT PTP Options sinking at a Resource Node require explicit §7.9.1.2 derated policy (ercot_rn_ptp_option_derated_v1) and are refused under ercot_crr_option_hub_lz_v1.");
                if (!IsoErcotSettlementPoints.IsHubOrLoadZone(sinkSettlementPointType))
                    throw new MarketDataException("iso_ftr_option_settlement_policy",
                        "ERCOT Hub/Load Zone option policy requires a sink settlement point of type HU, SH, AH, LZ, or LZ_DC.");
            }
            else if (settlementPolicy == IsoFtrOptionSettlementPolicy.ErcotRnPtpOptionDerated)
            {
                if (!IsoErcotSettlementPoints.IsResourceNode(sinkSettlementPointType))
                    throw new MarketDataException("iso_ftr_option_settlement_policy",
                        "ERCOT §7.9.1.2 Resource-Node derated option policy requires a sink settlement point of type RN, PCCRN, LCCRN, or PUN.");
            }
        }
        else
        {
            if (settlementPolicy != IsoFtrOptionSettlementPolicy.StandardDaSpreadOption)
                throw new MarketDataException("iso_ftr_option_settlement_policy",
                    $"ISO market '{market.Name}' options require standard_da_spread_option_v1.");
        }
    }

    private static void ValidateOptionPeriods(
        ImmutableArray<IsoOptionPeriodTerm> periods,
        IsoFtrOptionValuationPolicy valuationPolicy,
        IsoFtrVolatilityInputMode? volMode)
    {
        if (periods.IsDefaultOrEmpty)
            throw new MarketDataException("iso_ftr_period", "At least one settlement period is required.");
        if (!Enum.IsDefined(valuationPolicy))
            throw new MarketDataException("iso_ftr_option_valuation_policy", "Choose a supported FTR/CRR option valuation policy.");

        if (valuationPolicy == IsoFtrOptionValuationPolicy.BachelierHourlySpreadOption)
        {
            if (volMode is null || !Enum.IsDefined(volMode.Value))
                throw new MarketDataException("iso_ftr_option_vol_mode",
                    "Bachelier hourly spread option valuation requires an explicit volatility input mode.");
        }
        else if (volMode is not null)
        {
            throw new MarketDataException("iso_ftr_option_vol_mode",
                "Volatility input mode applies only to bachelier_hourly_spread_option_v1.");
        }

        for (var i = 0; i < periods.Length; i++)
        {
            var p = periods[i] ?? throw new MarketDataException("iso_ftr_period", "Settlement period cannot be null.");
            if (i > 0 && p.DeliveryFrom != periods[i - 1].DeliveryTo)
                throw new MarketDataException("iso_ftr_period", "Settlement periods must be contiguous and ordered.");

            switch (valuationPolicy)
            {
                case IsoFtrOptionValuationPolicy.MarkToAuctionOption:
                    if (p.PathForwardCurve is not null || p.SinkForwardCurve is not null || p.SourceForwardCurve is not null)
                        throw new MarketDataException("iso_ftr_mta_mark",
                            "Option MTA valuation must not bind forward curves.");
                    if (p.PathSpreadNormalVol is not null || p.SinkNormalVol is not null || p.SourceNormalVol is not null || p.NodalCorrelation is not null)
                        throw new MarketDataException("iso_ftr_option_vol_mode",
                            "Option MTA valuation does not accept volatility parameters.");
                    break;

                case IsoFtrOptionValuationPolicy.PathOptionMark:
                    if (p.PathForwardCurve is null || p.SinkForwardCurve is not null || p.SourceForwardCurve is not null)
                        throw new MarketDataException("iso_ftr_curve",
                            "Path option mark valuation requires an explicit path option forward curve and zero nodal curves.");
                    if (p.PathSpreadNormalVol is not null || p.SinkNormalVol is not null || p.SourceNormalVol is not null || p.NodalCorrelation is not null)
                        throw new MarketDataException("iso_ftr_option_vol_mode",
                            "Path option mark valuation does not accept model volatility parameters.");
                    break;

                case IsoFtrOptionValuationPolicy.BachelierHourlySpreadOption:
                    if (volMode == IsoFtrVolatilityInputMode.PathNormalSpreadVol)
                    {
                        if (p.PathForwardCurve is null || p.SinkForwardCurve is not null || p.SourceForwardCurve is not null)
                            throw new MarketDataException("iso_ftr_curve",
                                "Path-spread Bachelier valuation requires an explicit path spread forward curve and zero nodal curves.");
                        if (p.PathSpreadNormalVol is null || p.SinkNormalVol is not null || p.SourceNormalVol is not null || p.NodalCorrelation is not null)
                            throw new MarketDataException("bachelier_inputs",
                                "Path-spread Bachelier valuation requires explicit pathSpreadNormalVol and no nodal vol/correlation fields.");
                    }
                    else
                    {
                        if (p.PathForwardCurve is not null || p.SinkForwardCurve is null || p.SourceForwardCurve is null)
                            throw new MarketDataException("iso_ftr_curve",
                                "Nodal-vol Bachelier valuation requires explicit sink and source forward curves.");
                        if (p.PathSpreadNormalVol is not null || p.SinkNormalVol is null || p.SourceNormalVol is null || p.NodalCorrelation is null)
                            throw new MarketDataException("bachelier_inputs",
                                "Nodal-vol Bachelier valuation requires explicit sinkNormalVol, sourceNormalVol, and nodalCorrelation.");
                    }
                    break;
            }
        }
    }

    private static ImmutableArray<CurveRequest> CollectDeclaredCurves(
        ImmutableArray<IsoOptionPeriodTerm> periods,
        IsoFtrOptionValuationPolicy valuationPolicy,
        IsoFtrVolatilityInputMode? volMode)
    {
        if (valuationPolicy == IsoFtrOptionValuationPolicy.MarkToAuctionOption)
            return [];
        var curves = ImmutableArray.CreateBuilder<CurveRequest>();
        var seen = new HashSet<CurveRequest>();
        foreach (var p in periods)
        {
            if (p.PathForwardCurve is { } pf && seen.Add(pf)) curves.Add(pf);
            if (p.SinkForwardCurve is { } sk && seen.Add(sk)) curves.Add(sk);
            if (p.SourceForwardCurve is { } sr && seen.Add(sr)) curves.Add(sr);
        }
        return curves.ToImmutable();
    }

    public override ImmutableArray<CurveRequest> DependenciesAt(MarketSnapshot snapshot)
    {
        if (snapshot is null || !TradingInstant.IsSupported(snapshot.ValuationAt))
            throw new MarketDataException("side_context", "An explicit supported valuation snapshot is required.");
        if (OptionValuationPolicy == IsoFtrOptionValuationPolicy.MarkToAuctionOption)
            return [];

        var schedule = (IsoOptionSideSchedule)GenerateSchedule();
        var rule = ActualRule.ToIntervalActualRule(Clock);
        var knownAt = snapshot.Knowledge?.KnownAt ?? snapshot.MarketCutoff;
        var srcActuals = IndexActuals(MarketBinding?.SourceActuals ?? [], knownAt);
        var sinkActuals = IndexActuals(MarketBinding?.SinkActuals ?? [], knownAt);

        var active = ImmutableArray.CreateBuilder<CurveRequest>();
        var seen = new HashSet<CurveRequest>();
        foreach (var plan in schedule.Plans)
        {
            var hasLive = false;
            foreach (var interval in plan.DeliveryIntervals)
            {
                if (snapshot.ValuationAt >= interval.End) continue;
                if (srcActuals.TryGetValue(interval.Start, out var sa) &&
                    sinkActuals.TryGetValue(interval.Start, out var ska) &&
                    IsEligibleActual(rule, sa, interval, snapshot.ValuationAt) &&
                    IsEligibleActual(rule, ska, interval, snapshot.ValuationAt))
                    continue;
                hasLive = true;
                break;
            }
            if (!hasLive) continue;
            if (plan.Term.PathForwardCurve is { } pf && seen.Add(pf)) active.Add(pf);
            if (plan.Term.SinkForwardCurve is { } sk && seen.Add(sk)) active.Add(sk);
            if (plan.Term.SourceForwardCurve is { } sr && seen.Add(sr)) active.Add(sr);
        }
        return active.ToImmutable();
    }

    public override SideSchedule GenerateSchedule() =>
        ScheduleCache.GetValue(this, static side => side.BuildSchedule());

    private IsoOptionSideSchedule BuildSchedule()
    {
        var plans = ImmutableArray.CreateBuilder<IsoOptionPeriodPlan>(Periods.Length);
        for (var i = 0; i < Periods.Length; i++)
        {
            var term = Periods[i];
            var hours = TouGrid.CompileHours(term.DeliveryFrom, term.DeliveryTo, Clock);
            if (hours.IsEmpty)
                throw new MarketDataException("iso_ftr_period",
                    $"Settlement period {term.DeliveryFrom:yyyy-MM-dd} to {term.DeliveryTo:yyyy-MM-dd} contains zero eligible TOU hours.");
            var deliveries = hours.Select(h => h.Delivery).ToImmutableArray();
            var primaryCurve = term.PathForwardCurve ?? term.SinkForwardCurve;
            var valueTerm = new ValueSideTerm(
                i, ComponentKind.Payment, hours[0].Start, hours[^1].End, term.PaymentAt,
                new SidePaymentKey(Id, i, term.PaymentAt, Currency), primaryCurve);
            var row = new ScheduleRow(new ValueScheduleRow(Id, Currency, UnitQuantity, valueTerm, Implementation));
            plans.Add(new IsoOptionPeriodPlan(i, term, hours, deliveries, row));
        }
        return new IsoOptionSideSchedule(
            Id, Currency, UnitQuantity, Implementation, plans.ToImmutable(),
            Dependencies, DependenciesAt, Evaluate);
    }

    public override SideValuation PV(SideValuationContext context) => Evaluate(context);

    private IsoOptionSideValuation Evaluate(SideValuationContext context)
    {
        if (context is null)
            throw new MarketDataException("side_context", "Supply an explicit side valuation context.");

        var schedule = (IsoOptionSideSchedule)GenerateSchedule();
        var snapshot = context.Snapshot;
        var knownAt = snapshot.Knowledge?.KnownAt ?? snapshot.MarketCutoff;
        var rule = ActualRule.ToIntervalActualRule(Clock);

        var allSrc = MarketBinding?.SourceActuals ?? [];
        var allSink = MarketBinding?.SinkActuals ?? [];
        if (allSrc.Any(a => a.KnownAt > knownAt) || allSink.Any(a => a.KnownAt > knownAt))
            throw new MarketDataException("iso_ftr_actual", "Captured DA actual prices must be known at or before the active knowledge cutoff.");

        var srcByStart = IndexActuals(allSrc, maxKnownAt: null);
        var sinkByStart = IndexActuals(allSink, maxKnownAt: null);

        var mtaByPeriod = new Dictionary<(DateOnly, DateOnly), IsoFtrOptionMtaMark>();
        foreach (var mta in MarketBinding?.MtaMarks ?? [])
        {
            if (!mtaByPeriod.TryAdd((mta.DeliveryFrom, mta.DeliveryTo), mta.Mark))
                throw new MarketDataException("iso_ftr_mta_mark", "Duplicate option MTA clearing mark for the same settlement period.");
        }

        var detByStart = new Dictionary<DateTimeOffset, IsoOptionHourBillingDeterminant>();
        foreach (var det in MarketBinding?.BillingDeterminants ?? [])
        {
            if (det.KnownAt > knownAt)
                throw new MarketDataException("ercot_rn_option_determinants",
                    "ERCOT Resource-Node billing determinants must be known at or before the active knowledge cutoff.");
            if (!detByStart.TryAdd(det.HourStartUtc, det))
                throw new MarketDataException("ercot_rn_option_determinants",
                    $"Duplicate ERCOT Resource-Node billing determinant for operating hour {det.HourStartUtc:O}.");
        }

        var periodResults = new (IsoOptionPeriodPlan Plan, ExactMoney Amount, ExactUnitPrice MeanRate, bool HasProjected, int Settled, int Unsettled)[schedule.Plans.Length];
        var undueKeys = ImmutableArray.CreateBuilder<SidePaymentKey>();
        var totalSettled = 0;
        var totalUnsettled = 0;
        var totalDeratingAdjustment = ExactMoney.Zero(Currency);
        var oneMwh = new Quantity(One, EnergyQuantity);

        for (var i = 0; i < schedule.Plans.Length; i++)
        {
            var plan = schedule.Plans[i];
            var hasLiveNeeded = false;
            foreach (var interval in plan.DeliveryIntervals)
            {
                if (snapshot.ValuationAt >= interval.End) continue;
                if (srcByStart.TryGetValue(interval.Start, out var sa) &&
                    sinkByStart.TryGetValue(interval.Start, out var ska) &&
                    IsEligibleActual(rule, sa, interval, snapshot.ValuationAt) &&
                    IsEligibleActual(rule, ska, interval, snapshot.ValuationAt))
                    continue;
                hasLiveNeeded = true;
                break;
            }

            ExactUnitPrice? liveMtaRate = null;
            ExactUnitPrice? livePathOptionMark = null;
            LatticeDecimal? liveFwdSpread = null;
            LatticeDecimal? periodSpreadVol = null;

            if (hasLiveNeeded)
            {
                switch (OptionValuationPolicy)
                {
                    case IsoFtrOptionValuationPolicy.MarkToAuctionOption:
                        if (!mtaByPeriod.TryGetValue((plan.Term.DeliveryFrom, plan.Term.DeliveryTo), out var mtaMark))
                            throw new MarketDataException("iso_ftr_mta_missing",
                                $"Certified option MTA clearing mark is missing for period {plan.Term.DeliveryFrom:yyyy-MM-dd} to {plan.Term.DeliveryTo:yyyy-MM-dd}.");
                        liveMtaRate = mtaMark.NormalizedHourlyRate;
                        break;

                    case IsoFtrOptionValuationPolicy.PathOptionMark:
                        var optCurve = context.ExactPrice(plan.Term.PathForwardCurve!.Value);
                        if (optCurve.Unit != EnergyPriceUnit)
                            throw new MarketDataException("iso_ftr_unit_mismatch",
                                "Path option forward curve price unit must match the ISO market currency and energy unit with multiplier 1.");
                        if (optCurve.Ratio.Numerator < 0)
                            throw new MarketDataException("iso_ftr_option_mark_negative",
                                "Path option forward mark cannot be negative.");
                        livePathOptionMark = optCurve;
                        break;

                    case IsoFtrOptionValuationPolicy.BachelierHourlySpreadOption:
                        ExactUnitPrice liveSpreadForward;
                        if (VolatilityInputMode == IsoFtrVolatilityInputMode.PathNormalSpreadVol)
                        {
                            var spreadCurve = context.ExactPrice(plan.Term.PathForwardCurve!.Value);
                            if (spreadCurve.Unit != EnergyPriceUnit)
                                throw new MarketDataException("iso_ftr_unit_mismatch",
                                    "Path spread forward curve price unit must match the ISO market currency and energy unit with multiplier 1.");
                            liveSpreadForward = spreadCurve;
                            liveFwdSpread = LatticeDecimal.FromRatio(liveSpreadForward.Ratio);
                            periodSpreadVol = BachelierSpreadCallInputs.FromPathSpreadVol(
                                liveFwdSpread.Value,
                                LatticeDecimal.From(plan.Term.PathSpreadNormalVol!.Value),
                                ZeroLattice,
                                OneLattice).SpreadNormalVolatility;
                        }
                        else
                        {
                            var sinkCurve = context.ExactPrice(plan.Term.SinkForwardCurve!.Value);
                            var srcCurve = context.ExactPrice(plan.Term.SourceForwardCurve!.Value);
                            if (sinkCurve.Unit != EnergyPriceUnit || srcCurve.Unit != EnergyPriceUnit)
                                throw new MarketDataException("iso_ftr_unit_mismatch",
                                    "Sink and source forward curves must match the ISO market currency and energy unit with multiplier 1.");
                            var rawSpread = sinkCurve.Subtract(srcCurve);
                            liveSpreadForward = CongestionPayoffSign == 1 ? rawSpread : rawSpread.Scale(MinusOne);
                            liveFwdSpread = LatticeDecimal.FromRatio(liveSpreadForward.Ratio);
                            periodSpreadVol = BachelierSpreadCallInputs.FromNodalVols(
                                liveFwdSpread.Value,
                                LatticeDecimal.From(plan.Term.SinkNormalVol!.Value),
                                LatticeDecimal.From(plan.Term.SourceNormalVol!.Value),
                                LatticeDecimal.From(plan.Term.NodalCorrelation!.Value),
                                ZeroLattice,
                                OneLattice).SpreadNormalVolatility;
                        }
                        break;
                }
            }

            var periodCash = ExactMoney.Zero(Currency);
            var settled = 0;
            var unsettled = 0;

            foreach (var interval in plan.DeliveryIntervals)
            {
                var due = snapshot.ValuationAt >= interval.End;
                var hasSrc = srcByStart.TryGetValue(interval.Start, out var sa) && IsEligibleActual(rule, sa, interval, snapshot.ValuationAt);
                var hasSink = sinkByStart.TryGetValue(interval.Start, out var ska) && IsEligibleActual(rule, ska, interval, snapshot.ValuationAt);

                if (hasSrc && hasSink)
                {
                    settled++;
                    var rawSpread = ExactUnitPrice.FromPrice(ska!.Price).Subtract(ExactUnitPrice.FromPrice(sa!.Price));
                    var signedSpread = CongestionPayoffSign == 1 ? rawSpread : rawSpread.Scale(MinusOne);
                    var targetCash = signedSpread.Ratio.Numerator > 0
                        ? signedSpread.ExactTimes(oneMwh)
                        : ExactMoney.Zero(Currency);

                    if (OptionSettlementPolicy == IsoFtrOptionSettlementPolicy.ErcotRnPtpOptionDerated &&
                        targetCash.Ratio.Numerator > 0)
                    {
                        if (!detByStart.TryGetValue(interval.Start, out var det))
                            throw new MarketDataException("ercot_rn_option_determinants_missing",
                                $"ERCOT §7.9.1.2 Resource-Node option requires certified derating amount and hedge value billing determinants for hour {interval.Start:O}.");
                        var rnReceipt = IsoErcotRnOptionSettlement.CalculateHour(
                            targetCash, det.DeratingAmountPerMw, det.HedgeValuePerMw);
                        totalDeratingAdjustment = totalDeratingAdjustment.Add(rnReceipt.DeratingAdjustment);
                        periodCash = periodCash.Add(rnReceipt.HolderReceipt);
                    }
                    else
                    {
                        periodCash = periodCash.Add(targetCash);
                    }
                }
                else if (due)
                {
                    throw new MarketDataException("iso_ftr_unresolved_interval",
                        $"Ended delivery hour starting {interval.Start:O} has no captured source and sink DA actuals yet.");
                }
                else
                {
                    unsettled++;
                    if (OptionValuationPolicy == IsoFtrOptionValuationPolicy.MarkToAuctionOption)
                    {
                        periodCash = periodCash.Add(liveMtaRate!.ExactTimes(oneMwh));
                    }
                    else if (OptionValuationPolicy == IsoFtrOptionValuationPolicy.PathOptionMark)
                    {
                        periodCash = periodCash.Add(livePathOptionMark!.ExactTimes(oneMwh));
                    }
                    else
                    {
                        var remainingTicks = (interval.Start - snapshot.ValuationAt).Ticks;
                        var years = remainingTicks <= 0
                            ? ZeroLattice
                            : LatticeDecimal.FromRatio(new SignedRatio(remainingTicks, TimeSpan.TicksPerDay * 365L));
                        var inputs = BachelierSpreadCallInputs.FromPathSpreadVol(
                            liveFwdSpread!.Value, periodSpreadVol!.Value, years, OneLattice);
                        var hourlyCall = BachelierSpreadCall.UnitPrice(inputs).ToExact();
                        periodCash = periodCash.Add(ExactMoney.FromMoney(new Money(hourlyCall, Currency)));
                    }
                }
            }

            if (PaymentDatePolicy.IsOverdue(plan.Term.PaymentAt, snapshot.ValuationAt) && unsettled > 0)
                throw new MarketDataException("side_payment_due", "Overdue FTR option settlement period still has unsettled delivery hours.");

            if (!PaymentDatePolicy.IsDue(plan.Term.PaymentAt, snapshot.ValuationAt))
                undueKeys.Add(plan.Row.Key);

            var meanRate = ExactUnitPrice.FromFraction(
                periodCash.Ratio.Numerator, periodCash.Ratio.Denominator * plan.DeliveryIntervals.Length, EnergyPriceUnit);
            periodResults[i] = (plan, periodCash, meanRate, unsettled > 0, settled, unsettled);
            totalSettled += settled;
            totalUnsettled += unsettled;
        }

        var factors = undueKeys.Count == 0
            ? ImmutableDictionary<SidePaymentKey, SidePaymentFactor>.Empty
            : SidePaymentSchedule.ResolveFactors(context.Discounting, snapshot, undueKeys.ToImmutable());
        var rows = ImmutableArray.CreateBuilder<ScheduleRowValue>(periodResults.Length);
        foreach (var r in periodResults)
        {
            var factor = factors.GetValueOrDefault(r.Plan.Row.Key);
            var pv = factor is null ? r.Amount : r.Amount.Scale(factor.DiscountFactor);
            var curveRef = r.Plan.Term.PathForwardCurve?.Curve ?? r.Plan.Term.SinkForwardCurve?.Curve;
            rows.Add(new ScheduleRowValue(
                Id, null, ComponentKind.Payment, null, ExactQuantity.FromQuantity(UnitQuantity),
                VolumeState.Contractual, null, [], [],
                [new(ExactQuantity.FromQuantity(UnitQuantity), r.MeanRate,
                    r.HasProjected ? RowPriceState.Projected : RowPriceState.Actual,
                    curveRef, null, One, null)],
                r.Amount, One, Implementation, r.Plan.Term.PaymentAt, factor, pv, null, null,
                ValueCoverage.UnpaidCashPresentValue, null)
            { Row = r.Plan.Row });
        }

        return new IsoOptionSideValuation(
            schedule, context, rows.ToImmutable(), totalSettled, totalUnsettled, totalDeratingAdjustment);
    }

    private static Dictionary<DateTimeOffset, IntervalActual> IndexActuals(
        ImmutableArray<IsoFtrIntervalActualBinding> actuals,
        DateTimeOffset? maxKnownAt) =>
        IsoNodeCongestionSide.IndexActuals(actuals, maxKnownAt);

    private static bool IsEligibleActual(
        IntervalActualRule rule,
        IntervalActual actual,
        DeliveryInterval interval,
        DateTimeOffset valuationAt) =>
        actual.End == interval.End &&
        IsoNodeCongestionSide.IsEligibleActual(rule, actual, interval, valuationAt);
}
